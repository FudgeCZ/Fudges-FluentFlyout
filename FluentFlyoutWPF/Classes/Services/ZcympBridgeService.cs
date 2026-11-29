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

    /// <summary>Latest cover URL / title / repeat mode seen in the server JSON.</summary>
    public string? LastCover { get; private set; }
    public string LastTitle { get; private set; } = "";
    /// <summary>0 off, 1 all, 2 one; null when the (patched) server does not report it.</summary>
    public int? Repeat { get; private set; }

    /// <summary>Cover as an SMTC-style stream reference when SMTC itself has none.</summary>
    public global::Windows.Storage.Streams.IRandomAccessStreamReference? FallbackThumbnail(string? title)
    {
        if (string.IsNullOrEmpty(LastCover) || !Uri.TryCreate(LastCover, UriKind.Absolute, out var u)) return null;
        if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(LastTitle) ||
            !(LastTitle.Contains(title, StringComparison.OrdinalIgnoreCase) || title.Contains(LastTitle, StringComparison.OrdinalIgnoreCase))) return null;
        return global::Windows.Storage.Streams.RandomAccessStreamReference.CreateFromUri(u);
    }

    /// <summary>Sends a command to ZCYMP's patched now-playing server (see zcymp-addon). False when unsupported.</summary>
    public async Task<bool> ControlAsync(string cmd)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, Url + "control/" + cmd);
            req.Headers.Add("X-Zcymp-Control", "1");
            using var resp = await _http.SendAsync(req).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "ZCYMP control {0} failed", cmd);
            return false;
        }
    }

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
            LastTitle = title;
            LastCover = r.TryGetProperty("cover", out var cv) && cv.ValueKind == JsonValueKind.String ? cv.GetString() : null;
            Repeat = r.TryGetProperty("repeat", out var rp) && rp.ValueKind == JsonValueKind.String
                ? rp.GetString() switch { "all" => 1, "one" => 2, "off" => 0, _ => null } : null;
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
