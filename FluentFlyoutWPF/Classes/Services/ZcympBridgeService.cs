// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net.Http;
using System.Text.Json;

namespace FluentFlyoutWPF.Classes.Services;

/// <summary>
/// Reads ZCYMP (Zero Client Youtube Music Player) through its stock, documented
/// "Now-playing server" (Settings -> Integrations in ZCYMP, http://127.0.0.1:17636/).
/// Uses only that public JSON contract, so it keeps working across ZCYMP updates and
/// needs no patched binary. Fails silently when the server is off (SMTC still works).
/// </summary>
public sealed class ZcympBridgeService
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();
    public static ZcympBridgeService Instance { get; } = new();

    private const string Url = "http://127.0.0.1:17636/";
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMilliseconds(800) };
    private DateTime _downUntil = DateTime.MinValue;

    /// <summary>Last known server reachability (null = never tried).</summary>
    public bool? Reachability { get; private set; }

    /// <summary>True when the SMTC session belongs to ZCYMP.</summary>
    public static bool IsZcympSession(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return false;
        string id = sessionId.ToLowerInvariant();
        return id.Contains("zcymp") || id.Contains("zero client youtube music");
    }

    /// <summary>Current ZCYMP song (reusing the Pear bridge record). Null when idle/off.</summary>
    public async Task<YtmBridgeService.BridgeSong?> GetSongAsync()
    {
        if (DateTime.UtcNow < _downUntil) return null; // back off while ZCYMP is not serving
        try
        {
            using var resp = await _http.GetAsync(Url).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) { Down(); return null; }
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
            Reachability = true;
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            string? id = r.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
            if (string.IsNullOrEmpty(id)) return null;
            string title = r.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
            string artist = r.TryGetProperty("artist", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() ?? "" : "";
            bool playing = r.TryGetProperty("playing", out var p) && p.ValueKind == JsonValueKind.True;
            return new YtmBridgeService.BridgeSong(id, title, artist, !playing);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "ZCYMP now-playing server unreachable");
            Down();
            return null;
        }
    }

    private DateTime _lastEnsure = DateTime.MinValue;

    /// <summary>
    /// ZCYMP keeps its settings in %APPDATA%\zcymp\data\app.ron (survives updates).
    /// While ZCYMP is NOT running (it would overwrite the file on exit), flip
    /// "np_http" to "1" so the now-playing server is on at its next start.
    /// </summary>
    private void EnsureServerEnabled()
    {
        if ((DateTime.UtcNow - _lastEnsure).TotalMinutes < 1) return;
        _lastEnsure = DateTime.UtcNow;
        try
        {
            if (System.Diagnostics.Process.GetProcessesByName("zcymp").Length > 0) return;
            string path = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "zcymp", "data", "app.ron");
            if (!System.IO.File.Exists(path)) return;
            string text = System.IO.File.ReadAllText(path);
            var rx = new System.Text.RegularExpressions.Regex("(\"np_http\"\\s*:\\s*\")0(\")");
            if (!rx.IsMatch(text)) return;
            System.IO.File.WriteAllText(path, rx.Replace(text, "${1}1${2}"));
            Logger.Info("Enabled ZCYMP now-playing server in app.ron");
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Could not enable ZCYMP now-playing server");
        }
    }

    private void Down()
    {
        EnsureServerEnabled();
        Reachability = false;
        _downUntil = DateTime.UtcNow.AddSeconds(10);
    }
}
