using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;

namespace ApexCoach.Services;

public sealed class PostMatchContext
{
    public string ChampId { get; set; } = "";
    public string ChampName { get; set; } = "";
    public string Role { get; set; } = "";
    public double GameTime { get; set; }
    public int Kills { get; set; }
    public int Deaths { get; set; }
    public int Assists { get; set; }
    public string SourceBadge { get; set; } = "";
    public string BestBuild { get; set; } = "";
    public List<string> Allies { get; set; } = new();
    public List<string> Enemies { get; set; } = new();
    public string PatchVersion { get; set; } = "";
    public string Language { get; set; } = "en_US";
}

public sealed class FeedbackEntry
{
    public string TimestampUtc { get; set; } = DateTime.UtcNow.ToString("O");
    public bool Helpful { get; set; }
    public List<string> Tags { get; set; } = new();
    public string Comment { get; set; } = "";
    public PostMatchContext Context { get; set; } = new();
}

public sealed class FeedbackService
{
    private readonly string _logPath;
    private readonly HttpClient _http;

    public string LogPath => _logPath;

    public FeedbackService(string cacheDir)
    {
        Directory.CreateDirectory(cacheDir);
        _logPath = Path.Combine(cacheDir, "feedback_log.jsonl");
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("HopeDiff/2.0");
    }

    public static string BuildMarkdownReport(FeedbackEntry entry)
    {
        var c = entry.Context;
        string rating = entry.Helpful ? "👍 Helpful" : "👎 Needs Improvement";
        string tags = entry.Tags.Count > 0 ? string.Join(", ", entry.Tags) : "None";
        int mins = (int)(c.GameTime / 60.0);
        int secs = (int)(c.GameTime % 60.0);
        var sb = new StringBuilder();
        sb.AppendLine($"**HopeDiff Feedback** — {rating}");
        if (!string.IsNullOrEmpty(c.ChampName))
            sb.AppendLine($"- **Match**: {c.ChampName} ({c.Role}) | {c.Kills}/{c.Deaths}/{c.Assists} @ {mins:00}:{secs:00} | Patch {c.PatchVersion} [{c.Language}]");
        if (!string.IsNullOrEmpty(c.BestBuild))
            sb.AppendLine($"- **Build Shown**: {c.BestBuild} ({c.SourceBadge})");
        if (c.Enemies.Count > 0)
            sb.AppendLine($"- **Enemies**: {string.Join(", ", c.Enemies)}");
        sb.AppendLine($"- **Tags**: {tags}");
        if (!string.IsNullOrWhiteSpace(entry.Comment))
            sb.AppendLine($"- **Notes**: {entry.Comment.Trim()}");
        return sb.ToString().Trim();
    }

    public async Task<(bool SentOnline, bool OpenedBrowser, bool CopiedClipboard)> SubmitAsync(FeedbackEntry entry, string? feedbackUrl)
    {
        try
        {
            var line = JsonSerializer.Serialize(entry);
            await File.AppendAllTextAsync(_logPath, line + Environment.NewLine, Encoding.UTF8);
        }
        catch { }

        string markdown = BuildMarkdownReport(entry);
        bool copied = false;
        for (int attempt = 0; attempt < 3 && !copied; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(markdown, true);
                copied = true;
            }
            catch
            {
                await Task.Delay(25);
            }
        }

        string url = (feedbackUrl ?? "").Trim();
        if (string.IsNullOrEmpty(url))
            return (false, false, copied);

        // If creator configured a GitHub Issues / Form URL, open pre-filled link in browser
        if (url.Contains("github.com", StringComparison.OrdinalIgnoreCase) && url.Contains("/issues", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                string sep = url.Contains('?') ? "&" : "?";
                string title = Uri.EscapeDataString($"[Feedback] {(entry.Helpful ? "Positive" : "Issue")} - {entry.Context.ChampName} ({entry.Context.Role})");
                string body = Uri.EscapeDataString(markdown);
                string target = $"{url}{sep}title={title}&body={body}";
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
                return (true, true, copied);
            }
            catch { }
        }

        // Otherwise try JSON POST (supports Discord Webhooks, Formspree, Google Apps Script, or custom endpoint)
        if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                string safeContent = markdown.Length > 1900 ? markdown[..1900] + "..." : markdown;
                var payload = new
                {
                    content = safeContent,
                    helpful = entry.Helpful,
                    tags = entry.Tags,
                    comment = entry.Comment,
                    context = entry.Context,
                };
                var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                using var resp = await _http.PostAsync(url, content);
                if (resp.IsSuccessStatusCode)
                    return (true, false, copied);
            }
            catch { }
        }

        return (false, false, copied);
    }
}
