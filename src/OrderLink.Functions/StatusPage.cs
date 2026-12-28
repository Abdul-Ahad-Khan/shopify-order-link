using System.Net;
using System.Text;
using OrderLink.Core;
using OrderLink.Core.Storage;

namespace OrderLink.Functions;

/// <summary>One plain page for the person who looks after the orders.</summary>
public static class StatusPage
{
    private const string Style = """
        body{font:16px/1.5 system-ui,sans-serif;margin:0;background:#f4f5f7;color:#1d2433}
        main{max-width:960px;margin:0 auto;padding:32px 20px}
        h1{font-size:26px;margin:0 0 4px} h2{font-size:18px;margin:32px 0 10px} p{margin:0 0 12px;color:#4b5468}
        table{width:100%;border-collapse:collapse;background:#fff;border:1px solid #dde1e8}
        th,td{text-align:left;padding:10px 12px;border-bottom:1px solid #e8ebf0;vertical-align:top}
        th{font-size:13px;color:#4b5468;background:#fafbfc}
        .bad{color:#a4261d;font-weight:600}.wait{color:#8a5a00;font-weight:600}.good{color:#1b6b3a;font-weight:600}
        button{font:inherit;font-size:14px;padding:5px 11px;border:1px solid #b9c0cc;border-radius:6px;background:#fff;cursor:pointer}
        form{display:inline-block;margin:0 6px 6px 0}
        """;

    public static string Html(IReadOnlyList<EventRecord> records, CheckReport? report, DateTimeOffset now, string? code)
    {
        var waiting = records.Where(r => r.State == EventState.NeedsAttention).ToList();
        var html = new StringBuilder("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width\"><title>Order link</title><style>")
            .Append(Style).Append("</style></head><body><main><h1>Order link</h1>")
            .Append(waiting.Count switch
            {
                0 => "<p>Nothing needs you.</p>",
                1 => "<p class=\"bad\">1 order or refund needs you.</p>",
                var n => $"<p class=\"bad\">{n} orders or refunds need you.</p>"
            });

        if (waiting.Count > 0)
        {
            html.Append("<h2>Needs you</h2><table><tr><th>What</th><th>Why</th><th>Tries</th><th></th></tr>");
            foreach (var r in waiting)
                html.Append($"<tr><td>{E(r.Title)}</td><td>{E(r.Reason)}</td><td>{r.Attempts}</td><td>")
                    .Append(Button($"status/{r.Key}/try-again", "Try again", code)).Append(Button($"status/{r.Key}/handled", "I did it by hand", code)).Append("</td></tr>");
            html.Append("</table>");
        }

        html.Append("<h2>Daily check</h2>");
        if (report is null) html.Append("<p>It hasn't run yet.</p>");
        else
        {
            if (now - report.RanAt > TimeSpan.FromHours(26)) html.Append("<p class=\"bad\">The last check is more than a day old, so something stopped it.</p>");
            html.Append($"<p>{Time(report.RanAt)}: {report.OrdersMatching} of {report.OrdersChecked} paid orders match the accounts.</p>");
            if (report.Findings.Count > 0)
            {
                html.Append("<table><tr><th>What</th><th>Problem</th><th>Next</th></tr>");
                foreach (var f in report.Findings)
                    html.Append($"<tr><td>{E(f.What)}</td><td>{E(f.Problem)}</td><td class=\"{(f.Action == CheckAction.NeedsAttention ? "bad" : "wait")}\">{ActionText(f.Action)}</td></tr>");
                html.Append("</table>");
            }
        }
        html.Append("<p></p>").Append(Button("daily-check", "Check now", code));

        html.Append("<h2>Latest</h2><table><tr><th>What</th><th>State</th><th>Accounting</th><th>Tries</th><th>Last change</th></tr>");
        foreach (var r in records.Where(r => r.State != EventState.NeedsAttention).Take(50))
            html.Append($"<tr><td>{E(r.Title)}</td><td><span class=\"{Color(r.State)}\">{StateText(r, now)}</span>{(r.Reason is null ? "" : "<br>" + E(r.Reason))}</td><td>{E(r.AccountingId)}</td><td>{r.Attempts}</td><td>{Time(r.UpdatedAt)}</td></tr>");
        return html.Append("</table></main></body></html>").ToString();
    }

    private static string Button(string path, string text, string? code) =>
        $"<form method=\"post\" action=\"/api/{E(path)}{(code is null ? "" : "?code=" + E(Uri.EscapeDataString(code)))}\"><button>{text}</button></form>";

    private static string ActionText(CheckAction action) => action switch
    {
        CheckAction.SentAgain => "Sent again by the link",
        CheckAction.AlreadyKnown => "Already listed",
        _ => "Needs you"
    };

    private static string Color(EventState state) => state switch
    {
        EventState.Done => "good",
        EventState.Retrying or EventState.LeftForDailyCheck => "wait",
        _ => ""
    };

    private static string StateText(EventRecord r, DateTimeOffset now) => r.State switch
    {
        EventState.Done => "In the accounts",
        EventState.Retrying => r.NextTry > now ? $"Next try {Time(r.NextTry.Value)}" : "Trying again now",
        EventState.LeftForDailyCheck => "Left for the daily check",
        EventState.HandledByHand => "Handled by hand",
        _ => "Skipped"
    };

    private static string Time(DateTimeOffset time) => $"{time.UtcDateTime:d MMM HH:mm:ss} UTC";
    private static string E(string? text) => WebUtility.HtmlEncode(text ?? "");
}
