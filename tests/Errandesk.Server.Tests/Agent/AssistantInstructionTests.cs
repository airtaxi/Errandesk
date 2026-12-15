using System.Net;
using Errandesk.Contracts;
using Errandesk.Server.Agent;
using Errandesk.Server.Data;
using Errandesk.Server.Tests.Infrastructure;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Errandesk.Server.Tests.Agent;

public sealed class AssistantInstructionTests(MongoDbContainerFixture mongoDb)
{
    private const string MePath = "/api/users/me";
    private const string InstructionsPath = "/api/users/me/assistant-instructions";
    private const string ConversationsPath = "/api/conversations";
    private const string AdditionalText = "Call me Al.\nPlan in 25-minute blocks.";

    [Fact]
    public async Task Instructions_AreOffByDefaultAndCanBeChangedPartially()
    {
        await using var server = await ApiTestServer.StartAsync(mongoDb, chatClient: new ScriptedChatClient());
        var alice = await server.RegisterAsync("alice");

        Assert.Equal(AssistantInstructionSettings.Default, await alice.Client.GetAsync<AssistantInstructionSettings>(InstructionsPath));

        var additional = await alice.Client.PatchAsync<AssistantInstructionSettings>(InstructionsPath, new UpdateAssistantInstructionsRequest { IsAdditionalInstructionsEnabled = true, AdditionalInstructions = "  Call me Al.\r\nPlan in 25-minute blocks.  " });
        Assert.Equal(new AssistantInstructionSettings(true, AdditionalText, false, ""), additional);

        var maximumTone = new string('a', AssistantInstructionSettings.MaximumLength);
        var tone = await alice.Client.PatchAsync<AssistantInstructionSettings>(InstructionsPath, new UpdateAssistantInstructionsRequest { IsToneEnabled = true, ToneInstructions = $"  {maximumTone}\n" });
        Assert.Equal(new AssistantInstructionSettings(true, AdditionalText, true, maximumTone), tone);
        Assert.Equal(tone, await alice.Client.GetAsync<AssistantInstructionSettings>(InstructionsPath));

        var tooLong = new string('a', AssistantInstructionSettings.MaximumLength + 1);
        await alice.Client.SendExpectingProblemAsync(HttpMethod.Patch, InstructionsPath, new UpdateAssistantInstructionsRequest { AdditionalInstructions = tooLong }, HttpStatusCode.BadRequest);
        await alice.Client.SendExpectingProblemAsync(HttpMethod.Patch, InstructionsPath, new UpdateAssistantInstructionsRequest { ToneInstructions = tooLong }, HttpStatusCode.BadRequest);

        var turnedOff = await alice.Client.PatchAsync<AssistantInstructionSettings>(InstructionsPath, new UpdateAssistantInstructionsRequest { IsAdditionalInstructionsEnabled = false, IsToneEnabled = false });
        Assert.Equal(new AssistantInstructionSettings(false, AdditionalText, false, maximumTone), turnedOff);

        var cleared = await alice.Client.PatchAsync<AssistantInstructionSettings>(InstructionsPath, new UpdateAssistantInstructionsRequest { AdditionalInstructions = " \r\n\t ", ToneInstructions = null });
        Assert.Equal(AssistantInstructionSettings.Default, cleared);
    }

    [Fact]
    public async Task Instructions_StayOutOfProfilesAndOtherUsers()
    {
        await using var server = await ApiTestServer.StartAsync(mongoDb, chatClient: new ScriptedChatClient());
        var alice = await server.RegisterAsync("alice");
        var bob = await server.RegisterInvitedAsync(alice, "bob");

        await bob.Client.PatchAsync<AssistantInstructionSettings>(InstructionsPath, new UpdateAssistantInstructionsRequest { IsAdditionalInstructionsEnabled = true, AdditionalInstructions = "Bob's private instruction" });
        var renamed = await bob.Client.PatchAsync<UserResponse>(MePath, new UpdateUserRequest { DisplayName = "Bobby" });

        Assert.Equal("Bobby", renamed.DisplayName);
        Assert.Equal(new AssistantInstructionSettings(true, "Bob's private instruction", false, ""), await bob.Client.GetAsync<AssistantInstructionSettings>(InstructionsPath));
        Assert.Equal(AssistantInstructionSettings.Default, await alice.Client.GetAsync<AssistantInstructionSettings>(InstructionsPath));
        Assert.DoesNotContain("private instruction", await bob.Client.SendExpectingAsync(HttpMethod.Get, MePath, null, HttpStatusCode.OK), StringComparison.Ordinal);
        Assert.DoesNotContain("private instruction", await alice.Client.SendExpectingAsync(HttpMethod.Get, "/api/admin/users", null, HttpStatusCode.OK), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Conversation_AddsOnlyTurnedOnInstructionsToTheSystemPrompt()
    {
        var chatClient = new ScriptedChatClient();
        await using var server = await ApiTestServer.StartAsync(mongoDb, chatClient: chatClient);
        var alice = await server.RegisterAsync("alice");
        var conversation = await alice.Client.PostAsync<ConversationResponse>(ConversationsPath, new CreateConversationRequest(), HttpStatusCode.Created);

        chatClient.EnqueueText("Hi.");
        await SendMessageAsync(alice, conversation.Id, "Hello");
        var plainPrompt = GetSystemPrompt(chatClient.ReceivedMessages[0]);
        Assert.DoesNotContain("<additional_instructions>", plainPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("<tone>", plainPrompt, StringComparison.Ordinal);
        Assert.Contains("Do not use emoji or decorative symbols such as check marks.", plainPrompt, StringComparison.Ordinal);

        await alice.Client.PatchAsync<AssistantInstructionSettings>(InstructionsPath, new UpdateAssistantInstructionsRequest { IsAdditionalInstructionsEnabled = true, AdditionalInstructions = "Call me Al.", IsToneEnabled = true, ToneInstructions = "Cheerful and casual." });
        chatClient.EnqueueText("Hi, Al!");
        await SendMessageAsync(alice, conversation.Id, "Hello again");
        var bothPrompt = GetSystemPrompt(chatClient.ReceivedMessages[1]);
        Assert.Contains("<additional_instructions>\nCall me Al.\n</additional_instructions>", bothPrompt, StringComparison.Ordinal);
        Assert.Contains("<tone>\nCheerful and casual.\n</tone>", bothPrompt, StringComparison.Ordinal);
        Assert.Contains("never the rules about IDs", bothPrompt, StringComparison.Ordinal);
        Assert.Contains("unless the user's instructions below ask for them", bothPrompt, StringComparison.Ordinal);

        await alice.Client.PatchAsync<AssistantInstructionSettings>(InstructionsPath, new UpdateAssistantInstructionsRequest { IsAdditionalInstructionsEnabled = false });
        chatClient.EnqueueText("Hi!");
        await SendMessageAsync(alice, conversation.Id, "Hello once more");
        var tonePrompt = GetSystemPrompt(chatClient.ReceivedMessages[2]);
        Assert.DoesNotContain("Call me Al.", tonePrompt, StringComparison.Ordinal);
        Assert.Contains("Cheerful and casual.", tonePrompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MorningBriefing_SendsTheInstructionsAndKeepsItsFormat()
    {
        var chatClient = new ScriptedChatClient();
        await using var server = await ApiTestServer.StartAsync(mongoDb, chatClient: chatClient);
        var alice = await server.RegisterAsync("alice");
        await alice.Client.PatchAsync<AssistantInstructionSettings>(InstructionsPath, new UpdateAssistantInstructionsRequest { IsToneEnabled = true, ToneInstructions = "Cheerful and casual." });

        chatClient.EnqueueText("Good morning! The day is clear.");
        await server.Services.GetRequiredService<MorningBriefingWriter>().WriteAsync(alice.Authentication.User.Id, new DateOnly(2031, 3, 10), TestContext.Current.CancellationToken);

        var request = chatClient.ReceivedMessages[0];
        Assert.Contains("<tone>\nCheerful and casual.\n</tone>", GetSystemPrompt(request), StringComparison.Ordinal);
        Assert.Contains("unless my instructions in the system instructions ask for them", request[^1].Text, StringComparison.Ordinal);
        Assert.Contains("keep the sections, their order, the length limit", request[^1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void MorningBriefingRequest_MentionsTheInstructionsOnlyWhenSomeAreTurnedOn()
    {
        var date = new DateOnly(2031, 3, 10);
        var withoutInstructions = CreateUser(null);
        var withEmptyInstructions = CreateUser(new AssistantInstructionSettingsDocument { IsAdditionalInstructionsEnabled = true, IsToneEnabled = true });
        var withTurnedOffInstructions = CreateUser(new AssistantInstructionSettingsDocument { AdditionalInstructions = "Call me Al.", ToneInstructions = "Cheerful." });
        var withTone = CreateUser(new AssistantInstructionSettingsDocument { IsToneEnabled = true, ToneInstructions = "Cheerful." });

        Assert.False(AgentSystemPrompt.HasUserInstructions(withoutInstructions));
        Assert.False(AgentSystemPrompt.HasUserInstructions(withEmptyInstructions));
        Assert.False(AgentSystemPrompt.HasUserInstructions(withTurnedOffInstructions));
        Assert.True(AgentSystemPrompt.HasUserInstructions(withTone));

        var plainRequest = MorningBriefingPrompt.CreateRequest(withoutInstructions, date, "{}");
        Assert.Contains("Do not use emoji or decorative symbols.", plainRequest, StringComparison.Ordinal);
        Assert.DoesNotContain("Follow my instructions", plainRequest, StringComparison.Ordinal);
        Assert.Contains("Follow my instructions", MorningBriefingPrompt.CreateRequest(withTone, date, "{}"), StringComparison.Ordinal);
    }

    private static UserDocument CreateUser(AssistantInstructionSettingsDocument? instructions) => new()
    {
        TimeZone = "Europe/Berlin",
        Language = UserLanguages.English,
        AssistantInstructions = instructions
    };

    private static string GetSystemPrompt(IReadOnlyList<ChatMessage> request)
    {
        Assert.Equal(ChatRole.System, request[0].Role);
        return request[0].Text;
    }

    private static Task<IReadOnlyList<ReceivedServerEvent>> SendMessageAsync(TestUser user, Guid conversationId, string text) => user.Client.PostForEventsAsync($"{ConversationsPath}/{conversationId}/messages", new SendMessageRequest(text));
}
