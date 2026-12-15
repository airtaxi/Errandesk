using Errandesk.Client.Sync.Tests.Infrastructure;
using Errandesk.Contracts;
using Microsoft.Data.Sqlite;

namespace Errandesk.Client.Sync.Tests;

public sealed class LocalStoreTests : IDisposable
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), "errandesk-sync-tests", $"{Guid.NewGuid():N}.db");

    public void Dispose() => LocalStore.Delete(_databasePath);

    [Fact]
    public void Version1Database_IsClearedAndRecreatedAtVersion2()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
        using (var connection = new SqliteConnection($"Data Source={_databasePath};Pooling=False"))
        {
            connection.Open();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    CREATE TABLE tasks (id TEXT PRIMARY KEY, list_id TEXT NOT NULL, is_important INTEGER NOT NULL, is_completed INTEGER NOT NULL, due_date TEXT NULL, my_day_date TEXT NULL, reminder_at TEXT NULL, change_version INTEGER NOT NULL, payload TEXT NOT NULL);
                    CREATE TABLE sync_state (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                    CREATE TABLE outbox (sequence INTEGER PRIMARY KEY AUTOINCREMENT, operation_id TEXT NOT NULL UNIQUE, entity_type TEXT NOT NULL, entity_id TEXT NOT NULL, method TEXT NOT NULL, path TEXT NOT NULL, body TEXT NULL, attempts INTEGER NOT NULL DEFAULT 0, last_error TEXT NULL, created_at TEXT NOT NULL);
                    INSERT INTO sync_state (key, value) VALUES ('version', '5'), ('lastSyncedAt', '2031-03-10T09:00:00.0000000+00:00');
                    INSERT INTO outbox (operation_id, entity_type, entity_id, method, path, body, created_at) VALUES ('018f0000-0000-7000-8000-0000000000a1', 'task', '018f0000-0000-7000-8000-0000000000a2', 'POST', 'api/tasks', NULL, '2031-03-10T09:00:00.0000000+00:00');
                    PRAGMA user_version = 1;
                    """;
                command.ExecuteNonQuery();
            }
        }

        using var store = LocalStore.Open(_databasePath);

        Assert.Equal(0, store.Version);
        Assert.Null(store.LastSyncedAt);
        Assert.Equal(0, store.PendingOperationCount);
        Assert.Empty(store.GetAllTasks());
        using (var connection = new SqliteConnection($"Data Source={_databasePath};Mode=ReadOnly;Pooling=False"))
        {
            connection.Open();
            using (var versionCommand = connection.CreateCommand())
            {
                versionCommand.CommandText = "PRAGMA user_version";
                Assert.Equal(2L, versionCommand.ExecuteScalar());
            }

            using (var tablesCommand = connection.CreateCommand())
            {
                tablesCommand.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
                using var reader = tablesCommand.ExecuteReader();
                List<string> tableNames = [];
                while (reader.Read()) tableNames.Add(reader.GetString(0));
                Assert.Equal(["lists", "note_links", "notes", "outbox", "refresh_queue", "sync_state", "tasks"], tableNames);
            }

            using (var columnsCommand = connection.CreateCommand())
            {
                columnsCommand.CommandText = "PRAGMA table_info(tasks)";
                using var reader = columnsCommand.ExecuteReader();
                List<string> columnNames = [];
                while (reader.Read()) columnNames.Add(reader.GetString(1));
                Assert.Contains("next_reminder_at", columnNames);
                Assert.DoesNotContain("reminder_at", columnNames);
            }
        }

        var reminder = TestData.Reminder(Guid.CreateVersion7(), TestData.CreatedAt.AddHours(1));
        var task = TestData.Task(Guid.CreateVersion7(), Guid.CreateVersion7(), "After migration", 1, reminders: [reminder]);
        store.UpsertTask(task);
        Assert.Equal([task.Id], store.GetOpenTasksWithReminders().Select(taskWithReminder => taskWithReminder.Id));
    }
}
