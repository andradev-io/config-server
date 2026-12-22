using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace ConfigServer.Application.Api.Audit
{
    /// <summary>
    /// "Audit" settings: Enabled (default true), Path (default data/audit.jsonl, relative to the content root),
    /// MaxBytes per file (default 10 MiB, at least 1024), MaxFiles kept by rotation (default 5, at least 1), IncludeReads
    /// (default false: only mutations and denied requests are recorded; true also records GETs under /config and /api).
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

        public const long MinMaxBytes = 1024;

        /// <summary>
        /// Throws <see cref="InvalidOperationException"/> when MaxBytes &lt; 1024, MaxFiles &lt; 1, or Path is one of
        /// <paramref name="otherFiles"/> (files other stores write, e.g. the API key store: the JSON lines would corrupt it).
        /// Paths compare as full paths, ignoring case on Windows.
        /// </summary>
        public void Validate(IEnumerable<(string Setting, string Path)> otherFiles = null)
        {
            if (MaxBytes < MinMaxBytes)
                throw new InvalidOperationException($"{Section}:MaxBytes must be at least {MinMaxBytes} (current: {MaxBytes}).");
            if (MaxFiles < 1)
                throw new InvalidOperationException($"{Section}:MaxFiles must be at least 1 (current: {MaxFiles}).");
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var (setting, path) in otherFiles ?? Array.Empty<(string, string)>())
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                if (string.Equals(System.IO.Path.GetFullPath(path), Path, comparison))
                    throw new InvalidOperationException(
                        $"{PathKey} '{Path}' is the same file as {setting}. Point the audit log to its own file.");
            }
        }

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
                MaxBytes = maxBytes,
                MaxFiles = maxFiles,
                IncludeReads = section.GetValue("IncludeReads", false)
            };
        }
    }
}
