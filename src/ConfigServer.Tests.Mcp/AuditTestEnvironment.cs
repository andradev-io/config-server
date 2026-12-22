using System;
using System.IO;
using System.Runtime.CompilerServices;

namespace ConfigServer.Tests.Mcp
{
    /// <summary>
    /// Points the default audit log of every test host (WebApplicationFactory, AuthTestHost, ...) at a temp file of this
    /// test process, so no test writes data/audit.jsonl into the source tree. Environment variables override appsettings;
    /// a test that sets Audit:Path itself (in-memory settings) still wins. The folder is removed when the process exits.
    /// </summary>
    internal static class AuditTestEnvironment
    {
        public static string Directory { get; private set; }

        [ModuleInitializer]
        internal static void RedirectAuditLog()
        {
            Directory = Path.Combine(Path.GetTempPath(), "cfgaudit-mcptests-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N"));
            Environment.SetEnvironmentVariable("Audit__Path", Path.Combine(Directory, "audit.jsonl"));
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try
                {
                    if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, true);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            };
        }
    }
}
