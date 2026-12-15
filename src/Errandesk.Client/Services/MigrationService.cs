using System.Text.Json;
using Errandesk.Client.Helpers;
using Errandesk.Client.Models;

namespace Errandesk.Client.Services;

/// <summary>
/// Brings the data stored on this device up to the layout this version of the app uses. Migrations run once each, in the order of their version,
/// and the version of the last completed migration is kept in the local settings. A migration that fails runs again at the next start, and the later ones wait for it.
/// </summary>
public sealed class MigrationService(ApplicationSettingsService settingsService, SignedInUserStore signedInUserStore)
{
    /// <summary>Runs the migrations that have not completed yet. Must run at startup before anything reads the stored data.</summary>
    public void Run()
    {
        Func<bool>[] migrations = [MoveSignedInUserToFile];
        for (var version = (settingsService.LastMigrationVersion ?? -1) + 1; version < migrations.Length; version++)
        {
            bool isCompleted;
            try { isCompleted = migrations[version](); }
            catch (Exception) { isCompleted = false; }

            if (!isCompleted) return;
            settingsService.LastMigrationVersion = version;
        }
    }

    /// <summary>
    /// Version 0: moves the signed-in user's record from the local settings, where Windows limits a value to 8 KB, to <see cref="SignedInUserStore"/>.
    /// A record that cannot be read is dropped; the app then asks the server for the user at the next sign-in.
    /// </summary>
    private bool MoveSignedInUserToFile()
    {
        if (settingsService.LegacySignedInUser is not { } signedInUserJson) return true;

        SignedInUserRecord? record;
        try { record = JsonSerializer.Deserialize(signedInUserJson, ClientJsonSerializerContext.Default.SignedInUserRecord); }
        catch (JsonException) { record = null; }

        if (record is not null && !signedInUserStore.Write(record)) return false;
        settingsService.LegacySignedInUser = null;
        return true;
    }
}
