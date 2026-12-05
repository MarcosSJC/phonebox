using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>
/// nosso: os lembretes do Marcos são tarefas agendadas do Claude (na nuvem). Lê a lista com o login do Claude Code
/// (~/.claude/.credentials.json, o mesmo usado pelas cotas) e devolve o próximo disparo de cada tarefa ativa como um
/// evento do calendário "Lembretes", para o widget Agenda mostrar. Só leitura.
/// </summary>
public static partial class ClaudeReminders
{
    public const string CalendarName = "Lembretes";
    private const string Color = "#f472b6";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly string CredentialsPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", ".credentials.json");

    public static async Task<List<CalendarEvent>> Fetch(DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        string token;
        using (var creds = JsonDocument.Parse(await File.ReadAllTextAsync(CredentialsPath, ct)))
            token = creds.RootElement.GetProperty("claudeAiOauth").GetProperty("accessToken").GetString() ?? "";
        if (token.Length == 0) throw new InvalidOperationException("sem login do Claude Code");

        var found = new List<(string Title, long Start, bool Email)>();
        string? cursor = null;
        for (var page = 0; page < 20; page++)
        {
            var url = "https://api.anthropic.com/v1/code/triggers?limit=100" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Add("Authorization", "Bearer " + token);
            req.Headers.Add("anthropic-version", "2023-06-01");
            req.Headers.Add("anthropic-beta", "oauth-2025-04-20,ccr-triggers-2026-01-30");
            using var res = await Http.SendAsync(req, ct);
            res.EnsureSuccessStatusCode();
            await using var body = await res.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(body, cancellationToken: ct);
            foreach (var t in doc.RootElement.GetProperty("data").EnumerateArray())
            {
                if (!t.TryGetProperty("enabled", out var en) || en.ValueKind != JsonValueKind.True) continue;
                if (!t.TryGetProperty("next_run_at", out var nr) || nr.ValueKind != JsonValueKind.String
                    || !DateTimeOffset.TryParse(nr.GetString(), out var at)) continue;
                var utc = at.UtcDateTime;
                if (utc.Minute is 59 or 29) utc = utc.AddMinutes(1); // os alarmes são marcados 1 min antes da hora/meia hora
                if (utc < fromUtc || utc > toUtc) continue;
                var name = t.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                found.Add((Clean(name), new DateTimeOffset(utc).ToUnixTimeMilliseconds(), EmailMark().IsMatch(name)));
            }
            cursor = doc.RootElement.TryGetProperty("has_more", out var more) && more.ValueKind == JsonValueKind.True
                && doc.RootElement.TryGetProperty("next_cursor", out var nc) ? nc.GetString() : null;
            if (string.IsNullOrEmpty(cursor)) break;
        }

        // o mesmo lembrete costuma ter uma tarefa de aviso e outra de e-mail: fica uma só (a que não é de e-mail)
        var events = new List<CalendarEvent>();
        foreach (var g in found.GroupBy(f => (f.Start, FirstWord(f.Title))))
        {
            var best = g.OrderBy(f => f.Email).ThenBy(f => f.Title.Length).First();
            // nosso: destaque por 5 min na hora, depois some
            events.Add(new CalendarEvent(best.Title, best.Start, best.Start + 5 * 60_000L, false, null, CalendarName, Color)
                { Source = "claude-reminders" });
        }
        // nosso: depois de disparar, a tarefa já aponta o próximo horário (ou é desligada); o lembrete que está
        // acontecendo continua na lista até o fim dos 5 min de destaque
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var e in _last)
            if (e.Start <= now && e.End > now && !events.Any(x => x.Start == e.Start && x.Title == e.Title)) events.Add(e);
        _last = events;
        return events;
    }

    private static List<CalendarEvent> _last = [];

    private static string FirstWord(string s) => s.Split(' ', 2)[0].ToLowerInvariant();

    internal static string Clean(string name)
    {
        var s = name.Trim();
        s = Regex.Replace(s, @"^(push\s*\+\s*)?e-?mail\s*[—–-]\s*", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s*(·|[—–-])\s*(só\s+)?e-?mail\s*$", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"^\d{1,2}h(\d{2})?\s*[—–-]\s*", "");
        s = Regex.Replace(s, @"\s*[—–-]\s*\d{1,2}h(\d{2})?\b.*$", "");
        s = Regex.Replace(s, @"\s*\([^)]*\)\s*$", "");
        s = s.Trim();
        return s.Length == 0 ? name : char.ToUpper(s[0]) + s[1..];
    }

    [GeneratedRegex(@"e-?mail", RegexOptions.IgnoreCase)]
    private static partial Regex EmailMark();
}
