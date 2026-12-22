namespace ConfigServer.Application.Api.Audit
{
    /// <summary>
    /// <see cref="Microsoft.AspNetCore.Http.HttpContext.Items"/> keys a controller sets to enrich the audit entry of the
    /// current request. Only keys, scopes and short value-free text: never configuration values.
    /// </summary>
    public static class AuditItems
    {
        /// <summary>IReadOnlyList&lt;string&gt; of "scope:key" (at most <see cref="MaxChanges"/>).</summary>
        public const string Changes = "audit.changes";

        /// <summary>Short value-free text, e.g. <see cref="DryRun"/>.</summary>
        public const string Detail = "audit.detail";

        public const string DryRun = "dryRun";

        public const int MaxChanges = 50;
    }
}
