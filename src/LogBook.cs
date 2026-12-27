// The player's last log lines in memory, for the catalog's settings screen (Logs): everything the program writes
// to its output still goes there too.
using System.Text;

namespace StreamIso.Player;

sealed class LogBook : TextWriter
{
    public const int Size = 1000;

    public record Line(long At, string Level, string Text);

    static readonly object gate = new();
    static readonly Line?[] lines = new Line?[Size];
    static int next;
    static bool full;

    readonly TextWriter output;
    readonly StringBuilder partial = new();

    LogBook(TextWriter output) => this.output = output;

    public override Encoding Encoding => output.Encoding;

    /// <summary>Keeps what the program writes to its output and to its errors.</summary>
    public static void Install()
    {
        Console.SetOut(TextWriter.Synchronized(new LogBook(Console.Out)));
        Console.SetError(TextWriter.Synchronized(new LogBook(Console.Error)));
    }

    public override void Write(char value)
    {
        output.Write(value);
        lock (gate)
        {
            if (value == '\n')
            {
                Add(partial.ToString());
                partial.Clear();
            }
            else if (value != '\r')
            {
                partial.Append(value);
            }
        }
    }

    public override void Write(string? value)
    {
        if (value is null) return;
        foreach (var c in value) Write(c);
    }

    public override void WriteLine(string? value)
    {
        Write(value);
        Write('\n');
    }

    public override void Flush() => output.Flush();

    static void Add(string text)
    {
        if (text.Trim() == "") return;
        lines[next] = new Line(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Level(text), text);
        next = (next + 1) % Size;
        if (next == 0) full = true;
    }

    /// <summary>How serious a line is, by its words.</summary>
    public static string Level(string text)
    {
        var t = text.ToLowerInvariant();
        if (t.Contains("error") || t.Contains("failed") || t.Contains("exception")) return "error";
        if (t.Contains("warn") || t.Contains("stopped")) return "warning";
        return "info";
    }

    /// <summary>The lines kept, newest first.</summary>
    public static List<Line> Lines()
    {
        lock (gate)
        {
            var n = full ? Size : next;
            var list = new List<Line>(n);
            for (var i = 0; i < n; i++)
            {
                if (lines[(next - 1 - i + Size) % Size] is { } l) list.Add(l);
            }

            return list;
        }
    }
}
