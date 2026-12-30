using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using Unison.Protocol;

namespace Unison.Driver;

/// <summary>
/// The session's report, in its results folder: <c>report.html</c> for people (each test, its steps, what each step
/// did and how long it took, the apps' events, screenshots, why a test failed) and <c>results.json</c> for tools.
/// </summary>
internal static class Report
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static void Write(AutomationSession session)
    {
        IReadOnlyList<TestResult> tests = session.Tests;
        string folder = session.ResultsFolder;
        File.WriteAllText(Path.Combine(folder, "report.html"), Html(session, tests, folder), new UTF8Encoding(false));
        WriteJson(session);
    }

    /// <summary>Writes <c>results.json</c> only (fast incremental update per test without $O(N^2)$ HTML/Base64 regeneration).</summary>
    public static void WriteJson(AutomationSession session)
    {
        IReadOnlyList<TestResult> tests = session.Tests;
        string folder = session.ResultsFolder;
        ReportResults json = new(
            session.Timeline.FirstOrDefault()?.Time,
            Environment.MachineName,
            session.Options.Title,
            tests.Count(test => test.Passed),
            tests.Count(test => test.Failed),
            tests.Count(test => test.Skipped),
            tests.Count(test => test.NotRun),
            [
                .. tests.Select(test => new ReportTest(
                    test.Number,
                    test.Id,
                    test.Name,
                    test.Actors,
                    test.Outcome,
                    test.Error,
                    test.Duration.TotalMilliseconds,
                    Path.GetFileName(test.Folder),
                    test.Entries,
                    test.Metrics,
                    test.Intervened,
                    test.Attempt
                )),
            ]
        );
        File.WriteAllText(
            Path.Combine(folder, "results.json"),
            JsonSerializer.Serialize(json, DriverJson.Default.ReportResults),
            new UTF8Encoding(false)
        );
    }

    private static string E(string? text) => WebUtility.HtmlEncode(text ?? "");

    /// <summary>The small JPEG kept beside a screenshot, which the report holds itself.</summary>
    public static string SmallOf(string png) => Path.ChangeExtension(png, ".small.jpg");

    /// <summary>
    /// What an image shows in the report: its small JPEG written into the page, so the report shows its pictures
    /// wherever it is opened; the file beside it when there is none.
    /// </summary>
    private static string Source(string folder, string relative)
    {
        string small = Path.Combine(folder, SmallOf(relative).Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(small) ? "data:image/jpeg;base64," + Convert.ToBase64String(File.ReadAllBytes(small)) : relative;
    }

    /// <summary>A read or wait at least this long shows in the report without asking, and in its test's long waits.</summary>
    internal const double LongWaitMs = 2000;

    /// <summary>The most steps and waits a test's summary of times lists.</summary>
    private const int TimesShown = 10;

    /// <summary>
    /// A test's summary of where its time went: its steps from the longest, and its reads and waits of
    /// <see cref="LongWaitMs"/> or more, each with its share of the test.
    /// </summary>
    private static void Times(StringBuilder html, TestResult test)
    {
        IReadOnlyList<TimelineEntry> entries = test.Entries;
        List<(int Number, TimelineEntry Entry)> steps =
        [
            .. entries
                .Where(entry => entry.Kind == TimelineKind.Step)
                .Select((entry, index) => (index + 1, entry))
                .Where(step => step.entry.DurationMs is not null)
                .OrderByDescending(step => step.entry.DurationMs),
        ];
        List<TimelineEntry> waits =
        [
            .. entries
                .Where(entry => entry.Kind == TimelineKind.Read && entry.DurationMs >= LongWaitMs)
                .OrderByDescending(entry => entry.DurationMs),
        ];
        if (steps.Count < 2 && waits.Count == 0)
            return;
        double total = Math.Max(1, test.Duration.TotalMilliseconds);
        html.Append("<div class=\"times\">");
        void Table(string caption, IEnumerable<(string Name, double Ms)> rows, int count)
        {
            html.Append($"<table><caption>{E(caption)}</caption>");
            foreach ((string name, double ms) in rows.Take(TimesShown))
                html.Append(
                    $"<tr><td class=\"d\">{Duration(ms)}</td><td class=\"t\">{(ms / total * 100).ToString("0", Invariant)} %</td>"
                        + $"<td><span class=\"bar\" style=\"width:{Math.Max(1, ms / total * 160).ToString("0", Invariant)}px\"></span></td><td class=\"x\">{name}</td></tr>"
                );
            if (count > TimesShown)
                html.Append($"<tr><td></td><td></td><td></td><td class=\"x meta\">and {count - TimesShown} more</td></tr>");
            html.Append("</table>");
        }
        if (steps.Count >= 2)
            Table(
                "Steps, longest first",
                steps.Select(step => ($"{step.Number}. {E(step.Entry.Text)}", step.Entry.DurationMs!.Value)),
                steps.Count
            );
        if (waits.Count > 0)
            Table(
                $"Reads and waits of {Duration(LongWaitMs)} or more",
                waits.Select(wait => ((wait.App.Length > 0 ? E(wait.App) + ": " : "") + E(wait.Text), wait.DurationMs!.Value)),
                waits.Count
            );
        html.Append("</div>");
    }

    private static string Duration(double ms) =>
        ms < 1000 ? $"{ms.ToString("0", Invariant)} ms"
        : ms < 60000 ? $"{(ms / 1000).ToString("0.0", Invariant)} s"
        : $"{(int)(ms / 60000)} min {((ms % 60000) / 1000).ToString("0", Invariant)} s";

    private static string Html(AutomationSession session, IReadOnlyList<TestResult> tests, string folder)
    {
        int passed = tests.Count(test => test.Passed);
        int failed = tests.Count(test => test.Failed);
        int skipped = tests.Count(test => test.Skipped);
        string title = E(session.Options.Title);
        IReadOnlyList<TimelineEntry> all = session.Timeline;
        DateTimeOffset start = all.Count > 0 ? all[0].Time : DateTimeOffset.Now;
        string apps = string.Join(", ", all.Select(entry => entry.App).Where(app => app.Length > 0).Distinct());

        StringBuilder html = new();
        html.Append(
            """
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{{TITLE}}</title>
            <style>
            :root { --bg:#f6f6f7; --card:#fff; --ink:#1d1d1f; --muted:#6e6e73; --line:#e3e3e6; --accent:#394252; --pass:#1a7f37; --fail:#c62828; --event:#0b5cad; --code:#f0f0f2; }
            @media (prefers-color-scheme: dark) { :root { --bg:#161618; --card:#1f1f22; --ink:#ececef; --muted:#9a9aa0; --line:#333338; --pass:#3fb950; --fail:#ff6b6b; --event:#6cb6ff; --code:#2a2a2e; } }
            * { box-sizing:border-box; }
            body { margin:0; background:var(--bg); color:var(--ink); font:14px/1.45 "Segoe UI", system-ui, sans-serif; }
            header { padding:24px 32px 16px; border-bottom:3px solid var(--accent); background:var(--card); }
            h1 { margin:0 0 4px; font-size:22px; font-weight:600; }
            .meta { color:var(--muted); }
            .counts { margin-top:10px; display:flex; gap:16px; font-weight:600; }
            .pass { color:var(--pass); } .fail { color:var(--fail); } .skip { color:var(--muted); }
            main { padding:16px 32px 48px; max-width:1200px; }
            .controls { margin:8px 0 16px; color:var(--muted); }
            details.test { background:var(--card); border:1px solid var(--line); border-radius:8px; margin:12px 0; }
            details.test > summary { cursor:pointer; padding:12px 16px; display:flex; gap:12px; align-items:baseline; list-style:none; }
            details.test > summary::-webkit-details-marker { display:none; }
            .badge { font-size:12px; font-weight:700; padding:2px 8px; border-radius:10px; color:#fff; }
            .badge.pass { background:var(--pass); } .badge.fail { background:var(--fail); } .badge.skip { background:var(--muted); } .badge.run { background:var(--event); }
            .chart { margin:10px 0; } .chart svg { max-width:100%; height:auto; background:var(--card); } .chart .axis { stroke:var(--line); } .chart text { fill:var(--muted); font-size:11px; }
            .chart .title { fill:var(--ink); font-size:13px; font-weight:600; }
            .name { font-weight:600; font-size:15px; flex:1; }
            .took { color:var(--muted); }
            .body { padding:0 16px 16px; }
            .error { white-space:pre-wrap; background:var(--code); border-left:3px solid var(--fail); padding:8px 12px; margin:8px 0; font-family:Consolas, monospace; font-size:12.5px; }
            .step { margin-top:14px; }
            .step h3 { font-size:14px; margin:0 0 6px; }
            .step h3 .n { color:var(--accent); margin-right:6px; }
            .step h3 .took { font-weight:400; font-size:13px; margin-left:8px; font-variant-numeric:tabular-nums; }
            .times { margin:8px 0 4px; } .times table { width:auto; } .times caption { text-align:left; color:var(--muted); font-size:12.5px; padding-bottom:2px; }
            .times td { padding:1px 12px 1px 0; } .times td.d { width:auto; } .times td.x { max-width:640px; }
            .times .bar { display:inline-block; height:8px; background:var(--accent); opacity:.55; border-radius:2px; vertical-align:middle; }
            table { border-collapse:collapse; width:100%; }
            td { padding:2px 8px 2px 0; vertical-align:top; }
            td.t { color:var(--muted); width:64px; text-align:right; font-variant-numeric:tabular-nums; }
            td.app { color:var(--muted); width:120px; white-space:nowrap; overflow:hidden; text-overflow:ellipsis; max-width:120px; }
            td.d { color:var(--muted); width:70px; text-align:right; font-variant-numeric:tabular-nums; }
            tr.read td.x { color:var(--muted); }
            tr.event td.x { color:var(--event); }
            tr.note td.x { font-style:italic; }
            tr.failed td.x { color:var(--fail); font-weight:600; }
            tr.read { display:none; } body.reads tr.read, tr.read.long { display:table-row; }
            .err { color:var(--fail); font-size:12.5px; white-space:pre-wrap; }
            .shots { display:flex; flex-wrap:wrap; gap:10px; margin:8px 0; }
            .shots a { display:block; border:1px solid var(--line); border-radius:6px; overflow:hidden; background:var(--code); }
            .shots img { display:block; width:100%; height:auto; }
            .shots a { flex:1 1 0; min-width:220px; max-width:560px; }
            .shots span { display:block; font-size:12px; color:var(--muted); padding:2px 6px; }
            a { color:var(--event); }
            </style></head><body>
            """
        );
        html.Replace("{{TITLE}}", title);
        html.Append($"<header><h1>{title}</h1>");
        html.Append(
            $"<div class=\"meta\">{E(start.ToString("yyyy-MM-dd HH:mm", Invariant))} · {E(Environment.MachineName)}{(apps.Length > 0 ? " · " + E(apps) : "")}</div>"
        );
        html.Append($"<div class=\"counts\"><span class=\"pass\">{passed} passed</span>");
        if (failed > 0)
            html.Append($"<span class=\"fail\">{failed} failed</span>");
        if (skipped > 0)
            html.Append($"<span class=\"skip\">{skipped} not applicable</span>");
        int notRun = tests.Count(test => test.NotRun);
        if (notRun > 0)
            html.Append($"<span class=\"skip\">{notRun} not run</span>");
        html.Append($"<span class=\"meta\">{Duration(tests.Sum(test => test.Duration.TotalMilliseconds))}</span></div></header><main>");
        html.Append(
            $"<div class=\"controls\"><label><input type=\"checkbox\" onchange=\"document.body.classList.toggle('reads', this.checked)\"> Show every read and wait</label> (those of {Duration(LongWaitMs)} or more always show)</div>"
        );

        foreach (TestResult test in tests)
        {
            string relative = Path.GetFileName(test.Folder);
            string status =
                test.Passed ? "pass"
                : test.Skipped || test.NotRun ? "skip"
                : test.Ended ? "fail"
                : "run";
            string badge =
                test.Passed ? "PASSED"
                : test.Skipped ? "NOT APPLICABLE"
                : test.NotRun ? "NOT RUN"
                : test.Ended ? "FAILED"
                : "RUNNING";
            html.Append($"<details class=\"test\"{(test.Failed ? " open" : "")}><summary>");
            html.Append($"<span class=\"badge {status}\">{badge}</span>");
            html.Append(
                $"<span class=\"name\">{test.Number}. {E(test.Name)}</span><span class=\"took\">{Duration(test.Duration.TotalMilliseconds)}</span></summary>"
            );
            html.Append("<div class=\"body\">");
            if (test.Actors is { Count: > 0 } actors)
                html.Append(
                    $"<p class=\"meta\">{E(string.Join(" · ", actors.Select(actor => $"{actor.Key}: {string.Join(", ", actor.Value.Distinct())}")))}</p>"
                );
            if (test.Error is { } error)
                html.Append(test.Skipped || test.NotRun ? $"<p class=\"meta\">{E(error)}</p>" : $"<div class=\"error\">{E(error)}</div>");

            Times(html, test);

            int step = 0;
            bool open = false;
            bool inStep = false;
            List<(string File, string Text)> shots = [];
            void Close()
            {
                if (open)
                    html.Append("</table>");
                if (shots.Count > 0)
                {
                    html.Append("<div class=\"shots\">");
                    foreach ((string file, string text) in shots)
                        html.Append(
                            $"<a href=\"{E(relative + "/" + file)}\" target=\"_blank\"><img src=\"{E(Source(folder, relative + "/" + file))}\" alt=\"{E(text)}\"><span>{E(text)}</span></a>"
                        );
                    html.Append("</div>");
                    shots.Clear();
                }
                if (inStep)
                    html.Append("</div>");
                open = false;
                inStep = false;
            }
            void Open()
            {
                if (!inStep)
                {
                    html.Append("<div class=\"step\">");
                    inStep = true;
                }
                if (!open)
                {
                    html.Append("<table>");
                    open = true;
                }
            }
            foreach (TimelineEntry entry in test.Entries)
            {
                if (entry.Kind == TimelineKind.Test)
                    continue;
                if (entry.Kind == TimelineKind.Step)
                {
                    Close();
                    step++;
                    string took = entry.DurationMs is { } stepMs ? $"<span class=\"took\">{Duration(stepMs)}</span>" : "";
                    html.Append($"<div class=\"step\"><h3><span class=\"n\">{step}</span>{E(entry.Text)}{took}</h3>");
                    inStep = true;
                    continue;
                }
                if (entry.File is { } file && file.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                {
                    if (!inStep)
                    {
                        html.Append("<div class=\"step\">");
                        inStep = true;
                    }
                    shots.Add((file, $"{entry.App}: {entry.Text.Replace("Screenshot: ", "")}"));
                    continue;
                }
                if (entry.Kind == TimelineKind.Chart && entry.File is { } data)
                {
                    if (open)
                    {
                        html.Append("</table>");
                        open = false;
                    }
                    html.Append(Chart.Svg(entry.Text, Path.Combine(test.Folder, data), relative + "/" + data));
                    continue;
                }
                Open();
                string kind = entry.Kind switch
                {
                    TimelineKind.Read => "read",
                    TimelineKind.Event => "event",
                    TimelineKind.Note => "note",
                    _ => "action",
                };
                string offset = ((entry.Time - test.Started).TotalSeconds).ToString("0.00", Invariant);
                string text = E(entry.Text);
                if (entry.File is { } attached)
                    text += $" · <a href=\"{E(relative + "/" + attached)}\" target=\"_blank\">{E(attached)}</a>";
                if (entry.Error is { } failure && entry.Kind != TimelineKind.Event)
                    text += $"<div class=\"err\">{E(failure)}</div>";
                if (entry.Kind == TimelineKind.Read && entry.DurationMs >= LongWaitMs)
                    kind += " long";
                html.Append($"<tr class=\"{kind}{(entry.Error is not null && entry.Kind != TimelineKind.Event ? " failed" : "")}\">");
                html.Append(
                    $"<td class=\"t\">{offset}</td><td class=\"app\" title=\"{E(entry.App)}\">{E(entry.App)}</td><td class=\"x\">{text}</td>"
                );
                html.Append($"<td class=\"d\">{(entry.DurationMs is { } ms ? Duration(ms) : "")}</td></tr>");
            }
            Close();
            html.Append("</div></details>");
        }
        html.Append("</main></body></html>");
        return html.ToString();
    }
}
