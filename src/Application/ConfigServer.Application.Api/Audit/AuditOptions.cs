using System.IO;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace ConfigServer.Application.Api.Audit
{
    /// <summary>
    /// "Audit" settings: Enabled (default true), Path (default data/audit.jsonl, relative to the content root),
    /// MaxBytes per file (default 10 MiB), MaxFiles kept by rotation (default 5), IncludeReads (default false: only
    /// mutations and denied requests are recorded; true also records GETs under /config and /api).
    /// </summary>
    public sealed class AuditOptions
    {
        public const string Section = "Audit";
        public const string PathKey = Section + ":Path";
        public const string DefaultPath = "data/audit.jsonl";
        public const long DefaultMaxBytes = 10 * 1024 * 1024;
        public const int DefaultMaxFiles = 5;

        public bool Enabled { get; init; } = true;

        /// <summary>Absolute path of the current log file.</summary>
        public string Path { get; init; }

        public long MaxBytes { get; init; } = DefaultMaxBytes;
        public int MaxFiles { get; init; } = DefaultMaxFiles;
        public bool IncludeReads { get; init; }

        public static AuditOptions Load(IConfiguration configuration, IHostEnvironment environment)
        {
            var section = configuration.GetSection(Section);
            var configured = section["Path"];
            var maxBytes = section.GetValue("MaxBytes", DefaultMaxBytes);
            var maxFiles = section.GetValue("MaxFiles", DefaultMaxFiles);
            return new AuditOptions
            {
                Enabled = section.GetValue("Enabled", true),
                Path = System.IO.Path.GetFullPath(string.IsNullOrWhiteSpace(configured) ? DefaultPath : configured,
                    environment?.ContentRootPath ?? Directory.GetCurrentDirectory()),
                MaxBytes = maxBytes > 0 ? maxBytes : DefaultMaxBytes,
                MaxFiles = maxFiles > 0 ? maxFiles : DefaultMaxFiles,
                IncludeReads = section.GetValue("IncludeReads", false)
            };
        }
    }
}
