using System.Text;
using SqlAccountTroubleshooter.Core;
using SqlAccountTroubleshooter.Report;

namespace SqlAccountTroubleshooter.Cli;

/// <summary>
/// The status screen printed by `check`: verdict, what to do, one row per layer, times, then what could not be
/// checked and warnings. Plain ASCII labels; colour (label only) goes through Console.ForegroundColor, never as
/// escape codes in the text, and only when the caller says the output is an interactive console.
/// </summary>
public static class ConsoleScreen
{
    public const int FallbackWidth = 100;

    /// <summary>Console width, or the fallback when it is unavailable (redirected, no console).</summary>
    public static int Width()
    {
        try { var w = Console.WindowWidth; return w >= 40 ? w : FallbackWidth; }
        catch (Exception) { return FallbackWidth; }
    }

    /// <summary>Colour only on an interactive console and when NO_COLOR is not set.</summary>
    public static bool UseColor() =>
        !Console.IsOutputRedirected && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));

    /// <summary>Vietnamese prints correctly in cmd.exe only with UTF-8 output; set it when it is not set yet.
    /// Dispose restores the original encoding (the cmd window must not stay on 65001); never throws.</summary>
    public static IDisposable EnsureUtf8() => EnsureUtf8(() => Console.OutputEncoding, e => Console.OutputEncoding = e);

    public static IDisposable EnsureUtf8(Func<Encoding> get, Action<Encoding> set)
    {
        Encoding? original = null;
        try
        {
            var current = get();
            if (current.CodePage != 65001) { set(new UTF8Encoding(false)); original = current; }
        }
        catch (Exception) { original = null; /* keep the current encoding */ }
        return new Restore(original, set);
    }

    private sealed class Restore(Encoding? original, Action<Encoding> set) : IDisposable
    {
        private bool _done;
        public void Dispose()
        {
            if (_done || original is null) return;
            _done = true;
            try { set(original); } catch (Exception) { /* never throw */ }
        }
    }

    public static void Write(TextWriter w, CheckResult r, int width, bool color, string? header = null)
    {
        width = Math.Max(40, width - 1); // the last column wraps in cmd.exe
        var d = r.Diagnosis;
        var rows = StatusRows.Build(r);
        var nameWidth = Math.Min(30, rows.Max(x => x.Name.Length));
        foreach (var row in rows)
        {
            var label = StatusRows.Label(row.Status);
            if (color) WriteColored(w, label, row.Status); else w.Write(label);
            var name = row.Name.Length > nameWidth ? row.Name[..nameWidth] : row.Name.PadRight(nameWidth);
            var indent = label.Length + 1 + nameWidth + 2;
            var lines = Wrap(row.Text, width - indent);
            w.WriteLine($" {name}  {lines[0]}");
            foreach (var more in lines.Skip(1)) w.WriteLine(new string(' ', indent) + more);
        }
        w.WriteLine();

        if (d.FailureStart is not null)
            Line(w, "Bắt đầu lỗi / Failure start: " + (d.FailureStartIsLowerBound ? "trước / before " : "") + Rules.Fmt(d.FailureStart.Value), width);
        if (d.LastSuccess is not null)
            Line(w, "Truy vấn thành công gần nhất / Last successful query: " + Rules.Fmt(d.LastSuccess.Value), width);
        Line(w, $"Phản hồi API trong khoảng / API responses in window: {d.ResponsesInWindow}", width);

        if (d.NotChecked.Count > 0)
        {
            w.WriteLine();
            Line(w, "Không kiểm tra được / Could not check:", width);
            foreach (var n in d.NotChecked) Item(w, n, width);
        }
        if (r.Warnings.Count > 0)
        {
            w.WriteLine();
            Line(w, "Cảnh báo / Warnings:", width);
            foreach (var x in r.Warnings) Item(w, x, width);
        }

        // Verdict block last, so a short window (cmd default: 30 lines) keeps it on screen.
        w.WriteLine();
        Line(w, ReportBuilder.Verdict(d), width);
        Line(w, $"Mã / Code: {d.Primary.Code}  Tầng / Layer: {d.Primary.Layer}", width);
        Line(w, "Nên làm / What to do: " + ReportBuilder.WhatToDo(d.Primary.Code), width);
        if (header is not null) Line(w, header, width);
    }

    private static void WriteColored(TextWriter w, string label, RowStatus status)
    {
        var colour = status switch
        {
            RowStatus.Ok => ConsoleColor.Green,
            RowStatus.Warn => ConsoleColor.Yellow,
            RowStatus.Fail => ConsoleColor.Red,
            RowStatus.Unknown => ConsoleColor.Cyan,
            _ => ConsoleColor.DarkGray,
        };
        w.Flush();
        try
        {
            Console.ForegroundColor = colour;
            w.Write(label);
            w.Flush();
        }
        finally { Console.ResetColor(); }
    }

    private static void Line(TextWriter w, string text, int width)
    {
        foreach (var l in Wrap(text, width)) w.WriteLine(l);
    }

    private static void Item(TextWriter w, string text, int width)
    {
        var lines = Wrap(text, width - 2);
        w.WriteLine("- " + lines[0]);
        foreach (var l in lines.Skip(1)) w.WriteLine("  " + l);
    }

    /// <summary>Word wrap; a word longer than the width is cut. Never returns an empty list.</summary>
    public static List<string> Wrap(string text, int width)
    {
        width = Math.Max(10, width);
        var result = new List<string>();
        var line = new StringBuilder();
        foreach (var raw in text.Replace("\r", "").Replace('\n', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var word = raw;
            while (word.Length > width)
            {
                if (line.Length > 0) { result.Add(line.ToString()); line.Clear(); }
                result.Add(word[..width]);
                word = word[width..];
            }
            if (line.Length > 0 && line.Length + 1 + word.Length > width) { result.Add(line.ToString()); line.Clear(); }
            if (line.Length > 0) line.Append(' ');
            line.Append(word);
        }
        if (line.Length > 0 || result.Count == 0) result.Add(line.ToString());
        return result;
    }
}
