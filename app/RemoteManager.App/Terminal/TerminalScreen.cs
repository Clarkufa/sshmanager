using System.Text;
using VtNetCore.VirtualTerminal;
using VtNetCore.XTermParser;

namespace RemoteManager.Terminal;

/// <summary>VtNetCore engine plus the history scroll offset (ported from src/NativeTerminal.cs).</summary>
public sealed class TerminalScreen
{
    public static int HistoryLines = 3000;
    public readonly VirtualTerminalController Engine = new() { MaximumHistoryLines = HistoryLines };
    private readonly TerminalParser parser;
    public int HistoryOffset;

    public TerminalScreen(int columns, int rows, Action<byte[]> send)
    {
        Engine.SetUTF8();
        Engine.ResizeView(columns, rows);
        Engine.SendData += (sender, args) => send(args.Data);
        parser = new TerminalParser(Engine);
    }

    public void Feed(byte[] bytes)
    {
        int top = Engine.ViewPort.TopRow;
        parser.Feed(bytes);
        if (HistoryOffset > 0)
            HistoryOffset = Math.Clamp(HistoryOffset + Engine.ViewPort.TopRow - top, 0, Engine.ViewPort.TopRow);
    }

    /// <summary>The text of the visible rows (tests and accessibility).</summary>
    public string VisibleText()
    {
        var text = new StringBuilder();
        int first = Math.Max(0, Engine.ViewPort.TopRow - HistoryOffset);
        for (int row = 0; row < Engine.VisibleRows; row++)
        {
            var line = Engine.ViewPort.GetLine(first + row);
            if (line != null) foreach (var cell in line) text.Append(cell.Char == '\0' ? ' ' : cell.Char);
            text.Append('\n');
        }
        return text.ToString();
    }

    // Remote output can contain an unfinished OSC or DCS sequence. Keep its pending buffer bounded.
    private sealed class TerminalParser : DataConsumer
    {
        public TerminalParser(VirtualTerminalController terminal) : base(terminal) { }

        public void Feed(byte[] bytes)
        {
            if (InputBuffer.Remaining >= 65536) InputBuffer = new XTermInputBuffer();
            Push(bytes);
        }
    }
}
