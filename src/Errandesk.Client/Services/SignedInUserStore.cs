using System.Text.Json;
using Errandesk.Client.Helpers;
using Errandesk.Client.Models;
using Windows.Storage;

namespace Errandesk.Client.Services;

/// <summary>
/// Keeps the signed-in user's record in a file in the application's local folder, which only the current user can read on macOS and Linux.
/// Unlike a value in the local settings, the file has no size limit.
/// </summary>
public sealed class SignedInUserStore
{
    private const string FileName = "signed-in-user.json";

    private static string FilePath => Path.Combine(ApplicationData.Current.LocalFolder.Path, FileName);

    /// <summary>The stored record, or <see langword="null"/> when there is none or it cannot be read.</summary>
    public SignedInUserRecord? Read()
    {
        try
        {
            using var stream = File.OpenRead(FilePath);
            return JsonSerializer.Deserialize(stream, ClientJsonSerializerContext.Default.SignedInUserRecord);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>Replaces the stored record. The previous record stays when the file cannot be written.</summary>
    /// <returns><see langword="true"/> when the record was written.</returns>
    public bool Write(SignedInUserRecord record)
    {
        var temporaryFilePath = FilePath + ".tmp";
        try
        {
            var fileStreamOptions = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) fileStreamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporaryFilePath, fileStreamOptions)) JsonSerializer.Serialize(stream, record, ClientJsonSerializerContext.Default.SignedInUserRecord);
            File.Move(temporaryFilePath, FilePath, true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    public void Clear()
    {
        try { File.Delete(FilePath); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
