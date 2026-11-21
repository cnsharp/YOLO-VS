using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CnSharp.VSIX.Yolo
{
    /// <summary>
    /// One agent's metadata, deserialized from the embedded <c>agents.json</c> resource.
    /// This is the single source of truth for built-in agent data — it replaces the
    /// previously hardcoded <c>KnownAgents</c> / <c>DefaultSkipFlags</c> /
    /// <c>DefaultSkipEnvs</c> / <c>AgentIcons</c> data, so agent metadata is maintained
    /// in a data file (separated from the program) rather than hardcoded in code.
    /// </summary>
    public sealed class AgentDef
    {
        public string Id { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Command { get; set; } = string.Empty;
        public string SkipFlag { get; set; } = string.Empty;
        public string ResumeFlag { get; set; } = string.Empty;
        public string Icon { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public SkipEnvDef? SkipEnv { get; set; }
        public InstallSpec? Install { get; set; }
        /// <summary>Vendor-lifecycle status from the remote v2 catalog
        /// (active/maintaining/stale/closed/unknown). Bundled v1 entries omit it (= active).
        /// `closed` is the single terminal state (discontinued / offline).</summary>
        public string Status { get; set; } = "active";
        /// <summary>Whether this registry's install path works on each OS (v2, Meta/AGENTS.md §4).</summary>
        public PlatformSupport? PlatformSupport { get; set; }
        /// <summary>UTC+0 (…Z) timestamp of the agent's most recent upstream release (v2).</summary>
        public string LastReleaseAt { get; set; } = string.Empty;
    }

    /// <summary>Whether this registry's install path works on each OS (v2).</summary>
    public sealed class PlatformSupport
    {
        public string? Darwin { get; set; }
        public string? Win32 { get; set; }
        public string? Linux { get; set; }
    }

    /// <summary>Optional environment variable injected at launch (for agents without a skip flag).</summary>
    public sealed class SkipEnvDef
    {
        public string Name { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
    }

    /// <summary>
    /// How an agent is installed. <c>Type</c> is one of: npm | pip | brew | shell | url.
    /// <list type="bullet">
    ///   <item>npm/pip/brew: install via the named package manager (<c>Pkg</c>).</item>
    ///   <item>shell: run <c>Cmd</c> verbatim through the user's login shell (curl/irm installers, …).
    ///     <c>CmdWin</c> is the Windows-only variant (e.g. a PowerShell one-liner), used on Windows.
    ///     <c>UpdateCmd</c> (any type), when set, is the agent's own self-update subcommand (e.g.
    ///     <c>claude update</c>); it is first-class: the Update button runs it instead of the package
    ///     manager or re-running the installer.</item>
    ///   <item>url: no automatable package; the Install button opens <c>Url</c> in the browser instead.</item>
    /// </list>
    /// Describes how an agent is installed.
    /// </summary>
    public sealed class WebSource
    {
        public string Url { get; set; } = string.Empty;
        public string Pattern { get; set; } = string.Empty;
    }

    /// <summary>Structured source for the latest published version (mirrors the VSCode yolo product's agents.json).
    ///  When present, AgentUpdateChecker queries that source over HTTP instead of (or in addition to) the
    ///  package-manager shell probes, so shell/url agents still get a live latest badge.</summary>
    public sealed class LatestSpec
    {
        public string Npm { get; set; } = string.Empty;
        public string Github { get; set; } = string.Empty;
        public string Pypi { get; set; } = string.Empty;
        public string Brew { get; set; } = string.Empty;
        public WebSource? Web { get; set; }
    }

    public sealed class InstallSpec
    {
        public string Type { get; set; } = string.Empty;
        public string Pkg { get; set; } = string.Empty;
        public string Cmd { get; set; } = string.Empty;
        public string CmdWin { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public string UpdateCmd { get; set; } = string.Empty;

        /// <summary>Structured source for the latest published version (npm / github / pypi / brew / web).
        ///  When set, AgentUpdateChecker queries it over HTTP.</summary>
        public LatestSpec? Latest { get; set; }

        /// <summary>True when a structured latest source is declared (so the version checker can query it over HTTP).</summary>
        public bool HasLatestSource
        {
            get
            {
                if (Latest == null) return false;
                var l = Latest;
                return !string.IsNullOrEmpty(l.Npm) || !string.IsNullOrEmpty(l.Github)
                    || !string.IsNullOrEmpty(l.Pypi) || !string.IsNullOrEmpty(l.Brew)
                    || (l.Web != null && !string.IsNullOrEmpty(l.Web.Url));
            }
        }

        /// <summary>Whether the plugin can run this install head-less (everything except <c>url</c>).
        /// Data-model field (not platform-aware): whether the plugin can run this install head-less.</summary>
        public bool Automatable =>
            Type is "npm" or "pip" or "brew" or "shell";

        /// <summary>
        /// Whether this install can actually be run on the current OS. Same as <see cref="Automatable"/>
        /// except <c>brew</c> is <b>not</b> automatable on native Windows — Homebrew has no Windows
        /// port (it only runs under WSL2/Linux), so on Windows a <c>brew</c> spec falls back to opening
        /// the agent's site (MANUAL) instead of running a command that would always fail.
        /// </summary>
        public bool AutomatableOnPlatform
        {
            get
            {
                if (!Automatable) return false;
                if (Type == "brew" && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    return false;
                return true;
            }
        }

        /// <summary>Human-readable install target shown in the status line, e.g. the package or command.</summary>
        public string Target
        {
            get
            {
                switch (Type)
                {
                    case "npm":
                    case "pip":
                    case "brew":
                        return Pkg;
                    case "shell":
                        return (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && CmdWin.Length > 0) ? CmdWin : Cmd;
                    default:
                        return Url;
                }
            }
        }

        /// <summary>True when the Update button can perform a real upgrade (package-manager spec, or a shell
        ///  agent that declares its own update subcommand).</summary>
        public bool HasUpdateCommand =>
            Type is "npm" or "pip" or "brew" || UpdateCmd.Length > 0;
    }

    /// <summary>
    /// Loads agent metadata from the embedded <c>agents.json</c> resource and exposes
    /// lookup helpers. The live catalog is a snapshot that the startup hot-update can
    /// atomically replace; <see cref="CatalogChanged"/> notifies UI consumers to rebuild.
    /// </summary>
    public static class AgentRegistry
    {
        // Manifest resource name set explicitly in Yolo.csproj via LogicalName.
        private const string ResourceName = "CnSharp.VSIX.Yolo.agents.json";

        private static readonly object _lock = new object();

        /// <summary>Bundled catalog (embedded v1 resource), immutable. Merge base + fallback.</summary>
        public static IReadOnlyList<AgentDef> Bundled { get; } = Load();

        private static IReadOnlyList<AgentDef> _all = Bundled;

        /// <summary>All agents (bundled or hot-updated), in catalog order.</summary>
        public static IReadOnlyList<AgentDef> All
        {
            get { lock (_lock) return _all; }
        }

        private static Dictionary<string, AgentDef> _byId =
            Bundled.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);

        private static Dictionary<string, AgentDef> _byCommand =
            Bundled.ToDictionary(a => ExecutableNames.BaseName(a.Command), StringComparer.OrdinalIgnoreCase);

        /// <summary>Fired after a successful hot-update so panels can rebuild their agent lists.</summary>
        public static event Action? CatalogChanged;

        /// <summary>
        /// Monotonic counter bumped on every catalog replacement. Readers that cache a
        /// derived agent list (e.g. InstalledAgents._knownAgents) compare against it to
        /// detect that the catalog changed and rebuild — this guarantees they never keep
        /// an agent set built from the pre-update catalog.
        /// </summary>
        private static int _catalogVersion;
        public static int CatalogVersion { get { lock (_lock) return _catalogVersion; } }

        /// <summary>Visual Studio runs on Windows only: drop an entry solely when its
        /// <c>platformSupport.win32</c> is explicitly "unsupported". A missing
        /// PlatformSupport (legacy v1 entries / user-defined overrides) and "viaWsl"
        /// (win32 through WSL) are kept. See Meta/meta/CATALOG_MERGE.md stage A guards.</summary>
        public static bool IsSupportedOnThisOs(AgentDef def) =>
            def.PlatformSupport?.Win32 != "unsupported";

        /// <summary>Atomically replace the live catalog and rebuild the lookup maps.</summary>
        public static void ReplaceAll(IReadOnlyList<AgentDef> list)
        {
            if (list == null || list.Count == 0) return;
            var safe = list.Where(IsSupportedOnThisOs).ToList();
            if (safe.Count == 0) return;
            var byId = safe.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
            var byCommand = safe.ToDictionary(a => ExecutableNames.BaseName(a.Command), StringComparer.OrdinalIgnoreCase);
            lock (_lock)
            {
                _byId = byId;
                _byCommand = byCommand;
                _all = safe;
                _catalogVersion++;
            }
            CatalogChanged?.Invoke();
        }

        /// <summary>Restore the bundled catalog (discard a hot-updated one).</summary>
        public static void RestoreBundled() => ReplaceAll(Bundled);

        /// <summary>Lookup by id (case-insensitive).</summary>
        public static AgentDef? ById(string id)
        {
            lock (_lock) return id != null && _byId.TryGetValue(id, out var a) ? a : null;
        }

        /// <summary>Lookup by command base name (case-insensitive).</summary>
        public static AgentDef? ByCommand(string command)
        {
            lock (_lock) return command != null && _byCommand.TryGetValue(ExecutableNames.BaseName(command), out var a) ? a : null;
        }

        /// <summary>Lookup by command base name first, then by id — matching how skip-flag resolution is keyed.</summary>
        public static AgentDef? Lookup(string key) => ByCommand(key) ?? ById(key);

        public static string SkipFlagFor(string key) => Lookup(key)?.SkipFlag ?? string.Empty;

        public static string ResumeFlagFor(string key) => Lookup(key)?.ResumeFlag ?? string.Empty;

        /// <summary>Icon path for the agent id, or empty string if unset/unknown.</summary>
        public static string IconFor(string id) => ById(id)?.Icon ?? string.Empty;

        /// <summary>Home/download URL for the agent (keyed by command or id), or empty string if unset/unknown.</summary>
        public static string UrlFor(string key) => Lookup(key)?.Url ?? string.Empty;

        /// <summary>The install specification for the agent, or null if it declares none (custom tools, unknown).</summary>
        public static InstallSpec? InstallFor(string key) => Lookup(key)?.Install;

        /// <summary>
        /// Optional launch-time environment variable for the agent, or null if it has none.
        /// Keyed by command base name or id.
        /// </summary>
        public static IReadOnlyDictionary<string, string>? SkipEnvFor(string key)
        {
            var def = Lookup(key);
            if (def?.SkipEnv == null || string.IsNullOrEmpty(def.SkipEnv.Name))
                return null;
            return new Dictionary<string, string> { [def.SkipEnv.Name] = def.SkipEnv.Value };
        }

        private static IReadOnlyList<AgentDef> Load()
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                using var stream = asm.GetManifestResourceStream(ResourceName);
                if (stream == null)
                    return Array.Empty<AgentDef>();

                using var reader = new StreamReader(stream);
                return ParseCatalog(reader.ReadToEnd()).Where(IsSupportedOnThisOs).ToList();
            }
            catch
            {
                return Array.Empty<AgentDef>();
            }
        }

        /// <summary>
        /// Parse a catalog body: a legacy v1 flat array, or the v2 envelope
        /// <c>{schemaVersion, updatedAt, agents}</c> (v2 requires schemaVersion == 2).
        /// Extra v2 fields on each agent are ignored by JsonConvert. Returns empty on
        /// unrecognised input.
        /// </summary>
        public static IReadOnlyList<AgentDef> ParseCatalog(string raw)
        {
            try
            {
                var root = Newtonsoft.Json.Linq.JToken.Parse(raw);
                JArray? arr = null;
                if (root is JArray ja)
                    arr = ja;
                else if (root is JObject jo &&
                         jo["schemaVersion"]?.Type == JTokenType.Integer && (int)jo["schemaVersion"]! == 2 &&
                         jo["agents"] is JArray agents)
                    arr = agents;
                if (arr == null) return Array.Empty<AgentDef>();
                var list = JsonConvert.DeserializeObject<List<AgentDef>>(arr.ToString());
                return list ?? (IReadOnlyList<AgentDef>)Array.Empty<AgentDef>();
            }
            catch
            {
                return Array.Empty<AgentDef>();
            }
        }
    }
}
