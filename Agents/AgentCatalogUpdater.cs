using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace CnSharp.VSIX.Yolo
{
    /// <summary>
    /// Startup catalog hot-update for the Visual Studio edition. Fetches the official
    /// v2 agent catalog, merges it with the bundled catalog (dropping agents that are
    /// both outdated and not installed locally), replaces <see cref="AgentRegistry"/>'s
    /// live snapshot, and caches the result under %LocalAppData%\YoloVS so the editor
    /// works offline. The URL is locked to the official repo — no user-configurable
    /// endpoint (a malicious catalog could carry install commands that get executed).
    ///
    /// Mirrors agentCatalog.ts / AgentCatalogUpdater.kt; keep the merge rules in sync
    /// with Meta/meta/CATALOG_MERGE.md.
    /// </summary>
    public static class AgentCatalogUpdater
    {
        private const string CatalogUrl =
            "https://raw.githubusercontent.com/cnsharp/Agent-YOLO/main/meta/agents.json";
        private const string IconBaseUrl =
            "https://raw.githubusercontent.com/cnsharp/Agent-YOLO/main/resources/icons/agents/";
        private const int MaxBodyBytes = 2 * 1024 * 1024;

        /// <summary>`closed` is the single terminal state (discontinued / offline).
        /// stale / maintaining describe development pace, not end-of-life —
        /// see Meta/meta/CATALOG_MERGE.md.</summary>
        private static readonly HashSet<string> Outdated =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "closed" };
        private static readonly HashSet<string> KnownStatus =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "active", "maintaining", "stale", "closed", "unknown" };
        private static readonly Regex IdRe = new Regex("^[a-z][a-z0-9-]*$");
        private static readonly Regex IconRe = new Regex(@"^[A-Za-z0-9._-]+\.(svg|png)$");

        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            var c = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            c.DefaultRequestHeaders.UserAgent.TryParseAdd("agentyolo");
            return c;
        }

        private static string CacheDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YoloVS");
        private static string CacheFile => Path.Combine(CacheDir, "agents.remote.json");
        private static string IconDir => Path.Combine(CacheDir, "icons", "agents");

        private static string CanonStatus(string? s) =>
            !string.IsNullOrEmpty(s) && KnownStatus.Contains(s) ? s! : "unknown";

        private static string IdOf(AgentDef a) => string.IsNullOrWhiteSpace(a.Id) ? a.Command : a.Id;

        private static bool IsOutdatedAndUninstalled(AgentDef a, HashSet<string> installed) =>
            !installed.Contains(a.Command.ToLowerInvariant()) && Outdated.Contains(CanonStatus(a.Status));

        /// <summary>
        /// Canonical merge, stage A (see Meta/meta/CATALOG_MERGE.md): operate only on the
        /// two official catalogs. User-added agents are local-only (Options layer, stage B)
        /// and never enter here, so they cannot be touched by the outdated filter.
        /// </summary>
        public static IReadOnlyList<AgentDef> MergeCatalogs(
            IReadOnlyList<AgentDef> builtin,
            IReadOnlyList<AgentDef> remote,
            HashSet<string> installed)
        {
            var result = new Dictionary<string, AgentDef>(StringComparer.OrdinalIgnoreCase);
            foreach (var b in builtin) result[IdOf(b)] = b;
            foreach (var e in remote)
            {
                var id = IdOf(e);
                if (IsOutdatedAndUninstalled(e, installed))
                {
                    result.Remove(id);
                    continue;
                }
                result[id] = e;
            }
            return result.Count == 0 ? builtin.ToList() : result.Values.ToList();
        }

        /// <summary>Load the last-good merged catalog from disk (instant offline display).</summary>
        public static void LoadCached()
        {
            try
            {
                if (!File.Exists(CacheFile)) return;
                var parsed = AgentRegistry.ParseCatalog(File.ReadAllText(CacheFile));
                if (parsed.Count > 0) AgentRegistry.ReplaceAll(parsed);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("AgentCatalogUpdater.LoadCached: " + ex.Message);
            }
        }

        /// <summary>Schedule the startup refresh on a background thread.</summary>
        public static void RefreshOnStartup() => Task.Run(() => RefreshAsync());

        private class FetchResult
        {
            public string Text = string.Empty;
            public string? ETag;
        }

        private static FetchResult? Fetch(string? etag)
        {
            try
            {
                var req = new HttpRequestMessage(HttpMethod.Get, CatalogUrl);
                if (!string.IsNullOrEmpty(etag)) req.Headers.TryAddWithoutValidation("If-None-Match", etag);
#pragma warning disable VSTHRD002 // intentional synchronous wait on a background thread
                using (var resp = Http.SendAsync(req).GetAwaiter().GetResult())
                {
                    if ((int)resp.StatusCode == 304) return null; // not modified
                    if (!resp.IsSuccessStatusCode) return null;
                    var body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    if (Encoding.UTF8.GetByteCount(body) > MaxBodyBytes) return null;
                    return new FetchResult
                    {
                        Text = body,
                        ETag = resp.Headers.ETag?.Tag,
                    };
                }
#pragma warning restore VSTHRD002
            }
            catch
            {
                return null;
            }
        }

        private static IReadOnlyList<AgentDef> Validate(IReadOnlyList<AgentDef> list) => list.Where(a =>
            !string.IsNullOrWhiteSpace(a.Id) && IdRe.IsMatch(a.Id) &&
            !string.IsNullOrWhiteSpace(a.Command) && !string.IsNullOrWhiteSpace(a.DisplayName) &&
            (string.IsNullOrEmpty(a.Icon) || IconRe.IsMatch(a.Icon))
        ).Take(500).ToList();

        /// <summary>
        /// Fetch, merge, replace, persist. Never throws; failures keep the current catalog.
        /// The installed-agent rescan ALWAYS runs in <c>finally</c>, after the catalog
        /// step is final (200/304/failure), so it scans against the final merged catalog.
        /// Scanning before that would filter the UI against a stale agent set.
        /// </summary>
        public static async Task RefreshAsync()
        {
            try
            {
                await RefreshCoreAsync();
            }
            finally
            {
                // Download missing icons for the FINAL catalog on every path (200/304/failed):
                // a previous failed download must be retried even on a later 304.
                try
                {
                    DownloadMissingIconsAsync(AgentRegistry.All).GetAwaiter().GetResult();
                }
                catch
                {
                    // Icon download never blocks the UI refresh.
                }
                // Icons may have just been downloaded/overwritten; drop any cached
                // default glyphs so the rebuilt UI re-resolves to the real icons.
                AgentIconImage.ClearCache();
                // Installed detection runs only after the catalog is final. forceNotify
                // guarantees the dropdown rebuilds even if the set of installed CLIs
                // did not change but the catalog gained/lost agents.
                InstalledAgents.RescanCache(forceNotify: true);
            }
        }

        private static async Task RefreshCoreAsync()
        {
            var etag = YoloSettings.Instance.CatalogEtag;
            var result = Fetch(etag);
            if (result == null) return;

            var remote = Validate(AgentRegistry.ParseCatalog(result.Text));
            if (remote.Count == 0) return;
            var builtin = AgentRegistry.Bundled;
            if (builtin.Count == 0) return;

            // Installed set: prefer the persisted cache; if empty, probe the union live.
            var installed = new HashSet<string>(
                YoloSettings.Instance.CachedInstalledCommands.Select(c => c.ToLowerInvariant()),
                StringComparer.OrdinalIgnoreCase);
            if (installed.Count == 0)
            {
                installed = new HashSet<string>(
                    builtin.Concat(remote).Select(a => a.Command).Distinct()
                        .Where(AgentDetector.CanExecute).Select(c => c.ToLowerInvariant()),
                    StringComparer.OrdinalIgnoreCase);
            }

            var merged = MergeCatalogs(builtin, remote, installed);
            if (merged.Count == 0) return;

            // Persist last-good snapshot + etag (best effort).
            try
            {
                Directory.CreateDirectory(CacheDir);
                File.WriteAllText(CacheFile,
                    Newtonsoft.Json.JsonConvert.SerializeObject(merged), Encoding.UTF8);
                if (!string.IsNullOrEmpty(result.ETag))
                {
                    YoloSettings.Instance.CatalogEtag = result.ETag;
                    YoloSettings.Instance.Save();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("AgentCatalogUpdater cache: " + ex.Message);
            }

            AgentRegistry.ReplaceAll(merged);
        }

        /// <summary>Download icons not bundled and not yet cached, into %LocalAppData%\YoloVS\icons\agents.</summary>
        private static async Task DownloadMissingIconsAsync(IReadOnlyList<AgentDef> agents)
        {
            try
            {
                Directory.CreateDirectory(IconDir);
            }
            catch
            {
                return;
            }
            foreach (var a in agents)
            {
                var icon = a.Icon;
                if (string.IsNullOrWhiteSpace(icon) || !IconRe.IsMatch(icon)) continue;
                var target = Path.Combine(IconDir, icon);
                if (File.Exists(target)) continue;
                try
                {
                    var bytes = await Http.GetByteArrayAsync(IconBaseUrl + icon);
                    if (bytes.Length > 512 * 1024) continue;
                    bool ok = icon.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                        ? bytes.Length >= 8 && bytes.Take(8).SequenceEqual(
                            new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
                        : System.Text.Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 512))
                            .Contains("<svg", StringComparison.OrdinalIgnoreCase);
                    if (ok) File.WriteAllBytes(target, bytes);
                }
                catch
                {
                    // Icon is optional — the agent still renders with the default glyph.
                }
            }
        }
    }
}
