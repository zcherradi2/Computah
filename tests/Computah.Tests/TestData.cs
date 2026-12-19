using System.IO;
using System.Runtime.CompilerServices;

namespace Computah.Tests;

/// Every test run gets its own empty data folder, so the tests never touch the user's real database. The folder is
/// deleted when the run ends.
static class TestData
{
    [ModuleInitializer]
    internal static void Init()
    {
        var dir = Path.Combine(Path.GetTempPath(), "computah-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        Environment.SetEnvironmentVariable("COMPUTAH_DATA_DIR", dir);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Assist.Db.Close(); Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); } catch { }
            try { Directory.Delete(dir, recursive: true); } catch { }
        };
    }
}
