using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Ginga;

internal sealed class TerminalScreen
{
    public int Columns => cells.GetLength(1);
    public int Rows => cells.GetLength(0);
    public bool BracketedPaste { get; private set; }
    private const int HistoryLimit = 5_000;
    private readonly Cell[][] history = new Cell[HistoryLimit][];
    private readonly bool[] historyWrapped = new bool[HistoryLimit];
    private bool[] wrapped = new bool[24];
    private int historyStart;
    private int historyCount;
    private int scrollOffset;
    private Cell[,] cells = new Cell[24, 80];
    private TerminalStyle style;
    private readonly Stack<TerminalStyle> savedStyles = new();
    private string? activeLink;
    private (int Row, int Column)? promptEnd;
    private sealed class CommandMark(int row, int column)
    {
        public int Row = row;
        public int Column = column;
    }

    private readonly List<CommandMark> commandPrompts = [];
    private CommandMark? navigationMark;
    private CommandMark? outputStart;
    private CommandMark? outputEnd;
    private bool commandRunning;
    public bool CommandIntegration { get; private set; }
    public event Action<int?>? CommandFinished;
    public bool ReflowOnResize { get; set; } = true;
    public string? WordDelimiters { get; set; }
    private static readonly Regex UrlPattern = new(@"https?://[^\s<>""']+", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    private readonly System.Text.StringBuilder parameters = new();
    private int row;
    private int column;
    private bool wrapPending;
    private Mode mode;
    private readonly StringBuilder osc = new();
    public string? ReportedDirectory { get; private set; }
    public string? ReportedTitle { get; private set; }
    public int? DefaultForeground { get; private set; }
    public int? DefaultBackground { get; private set; }
    private char pendingSurrogate;
    private int glyphRow = -1;
    private int glyphColumn;
    private int marginTop;
    private int? marginBottom;
    private bool cursorVisible = true;
    private bool applicationCursor;
    private bool originMode;
    private readonly StringBuilder replies = new();
    private int savedRow;
    private int savedColumn;
    private PrimaryBuffer? primary;
    private record PrimaryBuffer(Cell[,] Cells, int Row, int Column, TerminalStyle Style,
        int ScrollOffset, bool WrapPending, int SavedRow, int SavedColumn, int MarginTop, int? MarginBottom, bool OriginMode, bool[] Wrapped);

    public bool ApplicationCursor => applicationCursor;
    public bool IsAlternateScreen => primary is not null;
    public bool IsAtEmptyPrompt => PromptInputBounds() is { } input && input.Start == input.End;

    public void LeavePrompt() => promptEnd = null;

    public (int Start, int End)? PromptInputBounds()
    {
        if (primary is not null || promptEnd is not { } prompt || row < prompt.Row || prompt.Row >= Rows)
            return null;

        int lastRow = prompt.Row;
        while (lastRow + 1 < Rows && wrapped[lastRow])
            lastRow++;
        if (row > lastRow || (row == prompt.Row && column < prompt.Column))
            return null;

        int start = prompt.Row * Columns + prompt.Column;
        int end = (lastRow + 1) * Columns;
        int cursor = row * Columns + column + (wrapPending ? 1 : 0);
        while (end > Math.Max(start, cursor))
        {
            int point = end - 1;
            var cell = cells[point / Columns, point % Columns];
            if (cell.Continuation || cell.Text is not (null or " "))
                break;
            end--;
        }
        int offset = scrollOffset * Columns;
        return (start + offset, end + offset);
    }
    public int MouseMode { get; private set; }
    public bool SgrMouse { get; private set; }
    public int CursorRow => row;
    public int CursorColumn => column;
    public bool CursorVisible => cursorVisible && scrollOffset == 0;
    public bool CursorAtRightMargin => wrapPending;
    public TerminalStyle CursorTextStyle => cells[row, column].Style;

    private readonly record struct Cell(string? Text, TerminalStyle Style, bool Continuation = false, string? Link = null);

    private enum Mode { Text, Escape, EscapeIntermediate, Csi, Osc, OscEscape }

    public int ScrollOffset => scrollOffset;
    public int AvailableHistory => primary is null ? historyCount : 0;

    public void Resize(int columns, int rows) => Resize(columns, rows, 0, 0);

    public (int Start, int End) Resize(int columns, int rows, int selectionStart, int selectionEnd)
    {
        if (columns == Columns && rows == Rows)
            return (selectionStart, selectionEnd);

        if (ReflowOnResize && columns != Columns && primary is null && marginTop == 0 && BottomMargin == Rows - 1)
            return Reflow(columns, rows, selectionStart, selectionEnd);

        glyphRow = -1;
        var resized = new Cell[rows, columns];
        int firstRow = Math.Max(0, row - rows + 1);
        for (int y = 0; y < firstRow; y++)
            SaveRow(y);

        int rowsToCopy = Math.Min(rows, Rows - firstRow);
        int columnsToCopy = Math.Min(columns, Columns);
        for (int y = 0; y < rowsToCopy; y++)
            Array.Copy(cells, (firstRow + y) * Columns, resized, y * columns, columnsToCopy);

        var newWrap = new bool[rows];
        if (columns == Columns)
            Array.Copy(wrapped, firstRow, newWrap, 0, rowsToCopy);
        wrapped = newWrap;
        if (primary is null)
            MoveCommandMarks(mark => (mark.Row - firstRow, Math.Min(mark.Column, columns)), -historyCount,
            rows);
        row -= firstRow;
        if (wrapPending && columns > Columns)
            column++;
        column = Math.Min(column, columns - 1);
        wrapPending = wrapPending && columns == Columns;
        cells = resized;
        marginTop = 0;
        marginBottom = null;
        for (int y = 0; y < Rows; y++)
            if (cells[y, 0].Continuation)
                cells[y, 0] = default;
        return (0, 0);
    }

    private (int Start, int End) Reflow(int columns, int rows, int start, int end)
    {
        int oldColumns = Columns;
        int visibleTop = historyCount - scrollOffset;
        int cursorRow = historyCount + row;
        int savedCursorRow = historyCount + savedRow;
        bool selection = start != end;
        var marks = CommandMarks().ToArray();
        (int Row, int Column)[] original =
        [
            (cursorRow, column + (wrapPending ? 1 : 0)),
            (visibleTop, 0),
            (visibleTop + start / oldColumns, start % oldColumns),
            (visibleTop + end / oldColumns, end % oldColumns),
            (savedCursorRow, savedColumn),
            .. marks.Select(mark => (historyCount + mark.Row, mark.Column))
        ];
        var mapped = new (int Row, int Column)[original.Length];
        var done = new bool[original.Length];
        var anchors = original.Select((point, index) => (point, index)).ToLookup(item => item.point, item => item.index);
        var widths = original.GroupBy(point => point.Row).ToDictionary(group => group.Key, group => group.Max(point => point.Column));
        var output = new List<(Cell[] Cells, bool Wrapped)>();
        Cell[] line = new Cell[columns];
        int x = 0;
        int lastScreenRow = row;
        for (int y = Rows - 1; y > row; y--)
            if (Enumerable.Range(0, oldColumns).Any(c => cells[y, c] != default))
            {
                lastScreenRow = y;
                break;
            }
        int oldRows = Math.Max(historyCount + lastScreenRow + 1, original.Max(point => point.Row + 1));

        void Emit(bool soft)
        {
            output.Add((line, soft));
            line = new Cell[columns];
            x = 0;
        }

        void Map(int sourceRow, int sourceColumn)
        {
            foreach (int i in anchors[(sourceRow, sourceColumn)])
                if (!done[i])
                {
                    mapped[i] = (output.Count, x);
                    done[i] = true;
                }
        }

        for (int y = 0; y < oldRows; y++)
        {
            int historyIndex = (historyStart + y) % HistoryLimit;
            int liveRow = y - historyCount;
            bool soft = y < historyCount ? historyWrapped[historyIndex] : liveRow < Rows && wrapped[liveRow];
            int length = y < historyCount ? history[historyIndex].Length : liveRow < Rows ? oldColumns : 0;
            Cell Read(int col) => y < historyCount ? history[historyIndex][col] : cells[liveRow, col];
            while (length > 0 && Read(length - 1) == default)
                length--;
            int anchorWidth = widths.GetValueOrDefault(y);

            for (int col = 0; col < length; col++)
            {
                Cell cell = Read(col);
                bool wide = !cell.Continuation && col + 1 < length && Read(col + 1).Continuation;
                if (x == columns || (wide && columns > 1 && x == columns - 1))
                    Emit(true);

                Map(y, col);
                if (wide)
                {
                    line[x++] = cell;
                    if (columns > 1)
                        line[x++] = Read(col + 1);
                    Map(y, ++col);
                }
                else
                    line[x++] = cell.Continuation ? default : cell;
            }
            // Preserve blank columns at the cursor without extending rows selected into trailing padding.
            int cursorWidth = y == cursorRow ? original[0].Column : 0;
            for (int col = length; col < Math.Max(length, cursorWidth); col++)
            {
                if (x == columns)
                    Emit(true);
                Map(y, col);
                x++;
            }
            for (int col = Math.Max(length, cursorWidth); col <= anchorWidth; col++)
                Map(y, col);

            if (!soft || y == oldRows - 1)
                Emit(false);
        }

        int liveStart = Math.Min(Math.Max(0, output.Count - rows), mapped[0].Row);
        int retainedStart = Math.Max(0, liveStart - HistoryLimit);
        Array.Clear(history);
        historyStart = 0;
        historyCount = liveStart - retainedStart;
        for (int i = 0; i < historyCount; i++)
            (history[i], historyWrapped[i]) = output[retainedStart + i];

        cells = new Cell[rows, columns];
        wrapped = new bool[rows];
        for (int y = 0; y < rows && liveStart + y < output.Count; y++)
        {
            var source = output[liveStart + y];
            for (int col = 0; col < columns; col++)
                cells[y, col] = source.Cells[col];
            wrapped[y] = source.Wrapped;
        }

        row = Math.Clamp(mapped[0].Row - liveStart, 0, rows - 1);
        column = Math.Min(mapped[0].Column, columns - 1);
        wrapPending = mapped[0].Column >= columns;
        savedRow = Math.Clamp(mapped[4].Row - liveStart, 0, rows - 1);
        savedColumn = Math.Min(mapped[4].Column, columns - 1);
        glyphRow = -1;
        marginTop = 0;
        marginBottom = null;
        if (scrollOffset > 0)
            scrollOffset = Math.Clamp(liveStart - mapped[1].Row, 0, historyCount);

        for (int i = 0; i < marks.Length; i++)
        {
            var point = mapped[i + 5];
            marks[i].Row = done[i + 5] ? point.Row - liveStart : int.MinValue;
            marks[i].Column = point.Column;
        }
        MoveCommandMarks(mark => (mark.Row, mark.Column), -historyCount, rows);

        int viewport = liveStart - scrollOffset;
        int Visible(int i) => Math.Clamp((mapped[i].Row - viewport) * columns + mapped[i].Column, 0, rows * columns);
        return selection ? (Visible(2), Visible(3)) : (0, 0);
    }

    public void Write(ReadOnlySpan<char> input)
    {
        foreach (char character in input)
        {
            if (pendingSurrogate != '\0')
            {
                char high = pendingSurrogate;
                pendingSurrogate = '\0';
                if (Rune.TryCreate(high, character, out Rune pair))
                {
                    WriteRune(pair);
                    continue;
                }
                WriteRune(Rune.ReplacementChar);
            }

            if (char.IsHighSurrogate(character))
                pendingSurrogate = character;
            else if (Rune.TryCreate(character, out Rune rune))
                WriteRune(rune);
            else
                WriteRune(Rune.ReplacementChar);
        }
    }

    public string TakeReplies()
    {
        string result = replies.ToString();
        replies.Clear();
        return result;
    }

    public bool Scroll(int rows)
    {
        navigationMark = null;
        int nextOffset = Math.Clamp(scrollOffset + rows, 0, primary is null ? historyCount : 0);
        if (nextOffset == scrollOffset)
            return false;

        scrollOffset = nextOffset;
        return true;
    }

    public bool ScrollToLatest() => Scroll(-scrollOffset);

    public IEnumerable<(string Text, TerminalStyle Style, bool Selected, int FixedCells)> GetRowRuns(
        int y, int selectionStart = 0, int selectionEnd = 0, int? markCaret = null)
    {
        int rowStart = y * Columns;
        var text = new StringBuilder();
        TerminalStyle runStyle = default;
        bool runSelected = false;

        for (int x = 0; x < Columns; x++)
        {
            Cell cell = ReadCell(y, x);
            if (cell.Continuation && x > 0)
                continue;

            bool wide = x + 1 < Columns && ReadCell(y, x + 1).Continuation;
            bool selected = IsSelected(x) || (wide && IsSelected(x + 1));
            bool markCursor = markCaret is int mark && (rowStart + x == mark || (wide && rowStart + x + 1 == mark));
            if (markCursor)
                selected = !selected;
            string glyph = cell.Text ?? " ";
            bool fixedWidth = wide || (cell.Text is { Length: > 1 });

            if (text.Length > 0 && (fixedWidth || cell.Style != runStyle || selected != runSelected))
            {
                yield return (text.ToString(), runStyle, runSelected, 0);
                text.Clear();
            }

            if (fixedWidth)
                yield return (glyph, cell.Style, selected, wide ? 2 : 1);
            else
            {
                runStyle = cell.Style;
                runSelected = selected;
                text.Append(glyph);
            }
        }
        if (text.Length > 0)
            yield return (text.ToString(), runStyle, runSelected, 0);

        bool IsSelected(int x) => rowStart + x >= selectionStart && rowStart + x < selectionEnd;
    }

    public string GetSelectedText(int start, int end, bool trimTrailing = true,
        Action<StringBuilder, string, TerminalStyle>? append = null, bool trimSpaces = false)
    {
        int shift = scrollOffset * Columns;
        start = Math.Max(start - shift, -AvailableHistory * Columns);
        end = Math.Min(end - shift, Rows * Columns);
        var text = new System.Text.StringBuilder();
        while (start < end)
        {
            int column = (start % Columns + Columns) % Columns;
            int row = (start - column) / Columns;
            int visibleRow = row + scrollOffset;
            int stop = Math.Min(Columns, end - row * Columns);
            while (trimTrailing && stop > column && ReadCell(visibleRow, stop - 1) is { Continuation: false } tail
                && (tail.Text is null || (trimSpaces && tail.Text == " ")))
                stop--;

            for (int x = column; x < stop; x++)
            {
                Cell cell = ReadCell(visibleRow, x);
                if (cell.Continuation && x == column && x > 0)
                    cell = ReadCell(visibleRow, x - 1);
                if (!cell.Continuation)
                {
                    if (append is null)
                        text.Append(cell.Text ?? " ");
                    else
                        append(text, cell.Text ?? " ", cell.Style);
                }
            }

            start = (row + 1) * Columns;
            if (start < end && !IsWrapped(visibleRow))
            {
                if (append is null)
                    text.Append('\n');
                else
                    append(text, "\n", default);
            }
        }

        return text.ToString();
    }

    public string GetLogicalLine(int point)
    {
        int start = point / Columns;
        int end = start;
        while (start > scrollOffset - AvailableHistory && IsWrapped(start - 1))
            start--;
        while (end + 1 < Rows + scrollOffset && IsWrapped(end))
            end++;
        return GetSelectedText(start * Columns, (end + 1) * Columns);
    }

    public (int Start, int End) GetWordBounds(int position)
    {
        int remainder = (position % Columns + Columns) % Columns;
        int y = Math.Clamp((position - remainder) / Columns, scrollOffset - AvailableHistory, Rows + scrollOffset - 1);
        int x = Math.Clamp(position - y * Columns, 0, Columns - 1);
        if (x > 0 && ReadCell(y, x).Continuation)
            x--;

        bool IsSeparator(int column)
        {
            var cell = ReadCell(y, column);
            return !cell.Continuation && (string.IsNullOrWhiteSpace(cell.Text)
                || (WordDelimiters is { Length: > 0 } delimiters && delimiters.Contains(cell.Text, StringComparison.Ordinal)));
        }

        bool separator = IsSeparator(x);
        int from = x;
        int to = x + 1;
        while (from > 0 && IsSeparator(from - 1) == separator)
            from--;
        while (to < Columns && IsSeparator(to) == separator)
            to++;
        return (y * Columns + from, y * Columns + to);
    }

    public (int Start, int End, string Url)? FindLink(int pivot, bool forward, bool detectUrls)
    {
        (int Start, int End, string Url)? first = null;
        (int Start, int End, string Url)? previous = null;
        (int Start, int End, string Url)? last = null;
        for (int y = scrollOffset - AvailableHistory; y < scrollOffset + Rows; y++)
        {
            foreach (var link in LinksOnRow(y, detectUrls))
            {
                first ??= link;
                if (forward && link.Start > pivot)
                    return link;
                if (link.Start < pivot)
                    previous = link;
                last = link;
            }
        }
        return forward ? first : previous ?? last;
    }

    private IEnumerable<(int Start, int End, string Url)> LinksOnRow(int y, bool detectUrls)
    {
        int rowStart = y * Columns;
        var links = new List<(int Start, int End, string Url)>();
        var text = new StringBuilder();
        var columns = new List<int>();
        for (int x = 0; x < Columns; x++)
        {
            Cell cell = ReadCell(y, x);
            if (cell.Link is { } url && (x == 0 || ReadCell(y, x - 1).Link != url))
            {
                int end = x + 1;
                while (end < Columns && ReadCell(y, end).Link == url)
                    end++;
                links.Add((rowStart + x, rowStart + end, url));
            }
            if (detectUrls && !cell.Continuation)
            {
                string glyph = cell.Text ?? " ";
                text.Append(glyph);
                for (int i = 0; i < glyph.Length; i++)
                    columns.Add(x);
            }
        }
        if (detectUrls)
        {
            foreach (Match match in UrlPattern.Matches(text.ToString()))
            {
                string url = match.Value.TrimEnd('.', ',', ')', ']', '!', ';');
                if (!IsWebLink(url))
                    continue;
                int start = rowStart + columns[match.Index];
                int end = rowStart + columns[match.Index + url.Length - 1] + 1;
                if (!links.Any(link => start < link.End && end > link.Start))
                    links.Add((start, end, url));
            }
        }
        return links.OrderBy(link => link.Start);
    }

    private static bool IsWebLink(string url) => url.Length <= 2048 && !url.Any(char.IsControl)
        && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    public (int Start, int End)? Find(string query, bool forward, ref int matchIndex)
    {
        var hits = FindMatches(query, StringComparison.OrdinalIgnoreCase, null);
        if (hits.Count == 0)
            return null;

        matchIndex = matchIndex < 0 ? (forward ? hits.Count - 1 : 0) : matchIndex % hits.Count;
        matchIndex = (matchIndex + (forward ? 1 : hits.Count - 1)) % hits.Count;
        var hit = hits[matchIndex];
        return RevealMatch(hit);
    }

    public List<(int Row, int Start, int End)> FindMatches(string query, StringComparison comparison, Regex? expression)
    {
        if (query.Length == 0)
            return [];
        var hits = new List<(int Row, int Start, int End)>();
        var text = new StringBuilder();
        var positions = new List<(int Row, int Column, int End)>();
        for (int y = primary is null ? -historyCount : 0; y < Rows; y++)
        {
            Cell[]? past = y < 0 ? history[(historyStart + historyCount + y) % HistoryLimit] : null;
            int width = past is null ? Columns : Math.Min(Columns, past.Length);
            Cell At(int x) => past is null ? cells[y, x] : past[x];
            while (width > 0 && At(width - 1).Text is null && !At(width - 1).Continuation)
                width--;

            for (int x = 0; x < width; x++)
            {
                Cell cell = At(x);
                if (cell.Continuation)
                    continue;
                string glyph = cell.Text ?? " ";
                int end = x + 1;
                while (end < width && At(end).Continuation)
                    end++;
                text.Append(glyph);
                for (int i = 0; i < glyph.Length; i++)
                    positions.Add((y, x, end));
            }
            if (y + 1 < Rows && IsWrapped(y + scrollOffset))
                continue;

            string line = text.ToString().TrimEnd();
            foreach (var (index, length) in Matches(line))
            {
                var first = positions[index];
                var last = positions[index + length - 1];
                hits.Add((first.Row, first.Column, (last.Row - first.Row) * Columns + last.End));
            }
            text.Clear();
            positions.Clear();
        }
        return hits;

        IEnumerable<(int Index, int Length)> Matches(string line)
        {
            if (expression is not null)
            {
                foreach (Match match in expression.Matches(line))
                    if (match.Length > 0)
                        yield return (match.Index, match.Length);
                yield break;
            }

            for (int index = line.IndexOf(query, comparison); index >= 0;
                index = line.IndexOf(query, index + query.Length, comparison))
                yield return (index, query.Length);
        }
    }

    public (int Start, int End) RevealMatch((int Row, int Start, int End) hit)
    {
        scrollOffset = Math.Clamp(-hit.Row, 0, historyCount);
        int rowStart = (hit.Row + scrollOffset) * Columns;
        return (rowStart + hit.Start, rowStart + hit.End);
    }

    private Cell ReadCell(int y, int x)
    {
        int screenRow = y - scrollOffset;
        if (screenRow >= 0)
            return cells[screenRow, x];

        Cell[] pastRow = history[(historyStart + historyCount + screenRow) % HistoryLimit];
        return x < pastRow.Length ? pastRow[x] : default;
    }

    private bool IsWrapped(int y)
    {
        int liveRow = y - scrollOffset;
        return liveRow >= 0 ? wrapped[liveRow]
            : historyWrapped[(historyStart + historyCount + liveRow) % HistoryLimit];
    }

    private void SaveRow(int screenRow)
    {
        if (primary is not null)
            return;
        var line = new Cell[Columns];
        for (int x = 0; x < Columns; x++)
            line[x] = cells[screenRow, x];
        int index = (historyStart + historyCount) % HistoryLimit;
        history[index] = line;
        historyWrapped[index] = wrapped[screenRow];
        if (historyCount == HistoryLimit)
            historyStart = (historyStart + 1) % HistoryLimit;
        else
            historyCount++;

        if (scrollOffset > 0)
            scrollOffset = Math.Min(scrollOffset + 1, historyCount);
    }

    private void WriteRune(Rune rune)
    {
        if (mode != Mode.Text || Rune.IsControl(rune))
        {
            glyphRow = -1;
            if (rune.IsBmp)
                Write((char)rune.Value);
            else if (mode == Mode.Osc && osc.Length <= 32768)
                osc.Append(rune.ToString());
            return;
        }

        string text = rune.ToString();
        if (rune.Value > 127 && glyphRow >= 0 && cells[glyphRow, glyphColumn].Text is { } previous)
        {
            string combined = previous + text;
            if (StringInfo.GetNextTextElementLength(combined) == combined.Length)
            {
                cells[glyphRow, glyphColumn] = cells[glyphRow, glyphColumn] with { Text = combined };
                return;
            }
        }

        int width = Math.Min(GetCellWidth(rune), Columns);
        if (width == 0)
            return;
        if (wrapPending || column + width > Columns)
        {
            wrapped[row] = true;
            column = 0;
            AdvanceRow();
        }
        ClearGlyphAt(row, column);
        if (width == 2)
            ClearGlyphAt(row, column + 1);
        glyphRow = row;
        glyphColumn = column;
        cells[row, column] = new Cell(text, style, Link: activeLink);
        if (width == 2)
            cells[row, column + 1] = new Cell(null, style, Continuation: true, Link: activeLink);
        column += width;
        wrapPending = column >= Columns;
        if (wrapPending)
            column = Columns - 1;
    }

    private void ClearGlyphAt(int y, int x)
    {
        if (cells[y, x].Continuation && x > 0)
            cells[y, x - 1] = default;
        else if (x + 1 < Columns && cells[y, x + 1].Continuation)
            cells[y, x + 1] = default;
        cells[y, x] = default;
    }

    private static int GetCellWidth(Rune rune)
    {
        if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark
            or UnicodeCategory.EnclosingMark or UnicodeCategory.Format)
            return 0;

        return rune.Value is
            >= 0x1100 and <= 0x115F or >= 0x2E80 and <= 0xA4CF or
            >= 0xAC00 and <= 0xD7A3 or >= 0xF900 and <= 0xFAFF or
            >= 0xFE10 and <= 0xFE6F or >= 0xFF01 and <= 0xFF60 or
            >= 0xFFE0 and <= 0xFFE6 or >= 0x1F1E6 and <= 0x1FAFF or
            >= 0x20000 and <= 0x3FFFD ? 2 : 1;
    }

    private void Write(char character)
    {
        if (mode is Mode.Osc or Mode.OscEscape)
        {
            if (character == '\a' || (mode == Mode.OscEscape && character == '\\'))
            {
                if (osc.Length <= 32768)
                    ApplyOsc(osc.ToString());
                osc.Clear();
                mode = Mode.Text;
            }
            else
            {
                if (mode == Mode.OscEscape && osc.Length <= 32768)
                    osc.Append('\x1b');
                if (character != '\x1b' && osc.Length <= 32768)
                    osc.Append(character);
                mode = character == '\x1b' ? Mode.OscEscape : Mode.Osc;
            }
            return;
        }

        if (character == '\x1b')
        {
            mode = Mode.Escape;
            return;
        }

        if (mode == Mode.EscapeIntermediate)
        {
            mode = Mode.Text;
            return;
        }

        if (mode == Mode.Escape)
        {
            parameters.Clear();
            mode = character switch
            {
                '[' => Mode.Csi, ']' => Mode.Osc,
                '(' or ')' or '*' or '+' or '#' => Mode.EscapeIntermediate,
                _ => Mode.Text
            };
            switch (character)
            {
                case '7': SaveCursor(); break;
                case '8': RestoreCursor(); break;
                case 'D': AdvanceRow(); break;
                case 'E': column = 0; AdvanceRow(); break;
                case 'M':
                    if (row == marginTop)
                        ShiftRows(marginTop, BottomMargin, -1);
                    else
                        row = Math.Max(0, row - 1);
                    break;
            }
            return;
        }

        if (mode == Mode.Csi)
        {
            if (character is >= '@' and <= '~')
            {
                ApplySequence(character);
                mode = Mode.Text;
            }
            else if (parameters.Length < 64)
            {
                parameters.Append(character);
            }
            return;
        }

        switch (character)
        {
            case '\r':
                column = 0;
                wrapPending = false;
                break;
            case '\n':
                wrapped[row] = false;
                AdvanceRow();
                break;
            case '\b':
                column = Math.Max(0, column - 1);
                wrapPending = false;
                break;
            case '\t':
                column = Math.Min(Columns - 1, (column / 8 + 1) * 8);
                wrapPending = false;
                break;
        }
    }

    private void ApplyOsc(string report)
    {
        if (report.StartsWith("9;9;", StringComparison.Ordinal))
        {
            string path = report[4..];
            if (!path.Any(char.IsControl) && Path.IsPathFullyQualified(path))
                ReportedDirectory = path;
        }
        else if (report.StartsWith("133;", StringComparison.Ordinal) && primary is null)
            ApplyCommandMark(report[4..]);
        else if (report.StartsWith("8;", StringComparison.Ordinal) && report.IndexOf(';', 2) is int separator && separator >= 0)
        {
            string url = report[(separator + 1)..];
            activeLink = IsWebLink(url) ? url : null;
        }
        else if (report.StartsWith("0;", StringComparison.Ordinal) || report.StartsWith("2;", StringComparison.Ordinal))
        {
            string title = report[2..];
            if (title.Length <= 256 && !title.Any(char.IsControl))
                ReportedTitle = string.IsNullOrWhiteSpace(title) ? null : title;
        }
        else if (report.StartsWith("10;", StringComparison.Ordinal) || report.StartsWith("11;", StringComparison.Ordinal))
        {
            string[] colors = report[3..].Split(';', 3);
            bool foreground = report[1] == '0';
            if (ParseOscColor(colors[0]) is int color)
            {
                if (foreground)
                    DefaultForeground = color;
                else
                    DefaultBackground = color;
            }
            if (foreground && colors.Length > 1 && ParseOscColor(colors[1]) is int background)
                DefaultBackground = background;
        }
        else if (report is "110" or "110;")
            DefaultForeground = null;
        else if (report is "111" or "111;")
            DefaultBackground = null;
    }

    private void ApplyCommandMark(string report)
    {
        switch (report)
        {
            case "A":
                CommandIntegration = true;
                if (commandPrompts.LastOrDefault()?.Row != row)
                    commandPrompts.Add(new(row, column));
                if (commandPrompts.Count > HistoryLimit)
                    commandPrompts.RemoveAt(0);
                break;
            case "B":
                promptEnd = (row, column);
                break;
            case "C":
                CommandIntegration = true;
                outputStart = new(row, column);
                outputEnd = null;
                commandRunning = true;
                break;
            default:
                if ((report is "D" || report.StartsWith("D;", StringComparison.Ordinal)) && commandRunning)
                {
                    outputEnd = new(row, column);
                    commandRunning = false;
                    int? status = report.Length > 2 && int.TryParse(report.AsSpan(2), out int code) ? code : null;
                    CommandFinished?.Invoke(status);
                }
                break;
        }
    }

    private IEnumerable<CommandMark> CommandMarks()
    {
        foreach (var mark in commandPrompts)
            yield return mark;
        if (outputStart is not null)
            yield return outputStart;
        if (outputEnd is not null)
            yield return outputEnd;
    }

    private void MoveCommandMarks(Func<CommandMark, (int Row, int Column)> move, int top, int bottom)
    {
        foreach (var mark in CommandMarks())
            (mark.Row, mark.Column) = move(mark);
        commandPrompts.RemoveAll(mark => mark.Row < top || mark.Row >= bottom);
        if (outputStart is { } first && (first.Row < top || first.Row >= bottom))
            outputStart = null;
        if (outputEnd is { } last && (last.Row < top || last.Row >= bottom))
            outputEnd = null;
    }

    public (int Start, int End)? JumpToCommand(bool forward)
    {
        if (primary is not null || commandPrompts.Count == 0)
            return null;
        int index = navigationMark is null ? -1 : commandPrompts.IndexOf(navigationMark);
        if (index < 0)
        {
            int rowInView = scrollOffset == 0 ? row : -scrollOffset;
            index = forward ? commandPrompts.FindIndex(mark => mark.Row > rowInView)
                : commandPrompts.FindLastIndex(mark => mark.Row < rowInView);
        }
        else
            index += forward ? 1 : -1;
        if (index < 0 || index >= commandPrompts.Count)
            return null;
        navigationMark = commandPrompts[index];
        int target = navigationMark.Row;
        scrollOffset = Math.Clamp(-target, 0, historyCount);
        int start = (target + scrollOffset) * Columns;
        return (start, start + Columns);
    }

    public string? LastCommandOutput()
    {
        if (primary is not null || outputStart is not { } first || outputEnd is not { } last)
            return null;
        int start = (first.Row + scrollOffset) * Columns + first.Column;
        int end = (last.Row + scrollOffset) * Columns + last.Column;
        return start <= end ? GetSelectedText(start, end).TrimEnd('\r', '\n') : null;
    }

    private static int? ParseOscColor(string color)
    {
        if (color.Length == 7 && color[0] == '#'
            && int.TryParse(color.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int hex))
            return 0x1000000 | hex;
        if (!color.StartsWith("rgb:", StringComparison.Ordinal))
            return null;
        var components = color[4..].Split('/');
        if (components.Length != 3)
            return null;
        int rgb = 0;
        foreach (string part in components)
        {
            if (part.Length is < 1 or > 4 || !int.TryParse(part, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int value))
                return null;
            int maximum = (1 << (4 * part.Length)) - 1;
            rgb = (rgb << 8) | ((value * 255 + maximum / 2) / maximum);
        }
        return 0x1000000 | rgb;
    }

    private int BottomMargin => marginBottom ?? Rows - 1;

    private void AdvanceRow()
    {
        wrapPending = false;
        if (row == BottomMargin)
            ShiftRows(marginTop, BottomMargin, 1, keepHistory: marginTop == 0 && BottomMargin == Rows - 1);
        else
            row = Math.Min(row + 1, Rows - 1);
    }

    private void ShiftRows(int start, int end, int delta, bool keepHistory = false)
    {
        int count = Math.Min(Math.Abs(delta), end - start + 1);
        if (promptEnd is { } prompt && prompt.Row >= start && prompt.Row <= end)
        {
            int target = prompt.Row - Math.Sign(delta) * count;
            promptEnd = target >= start && target <= end ? (target, prompt.Column) : null;
        }
        if (primary is null && (commandPrompts.Count > 0 || outputStart is not null))
        {
            int projectedHistory = keepHistory && delta > 0 ? Math.Min(HistoryLimit, historyCount + count) : historyCount;
            MoveCommandMarks(mark =>
            {
                if (keepHistory && delta > 0 && mark.Row < start)
                    return (mark.Row - count, mark.Column);
                if (mark.Row < start || mark.Row > end)
                    return (mark.Row, mark.Column);
                int target = mark.Row - Math.Sign(delta) * count;
                return (target > end || (!keepHistory && target < start) ? int.MinValue : target, mark.Column);
            }, -projectedHistory, Rows);
        }
        int moved = (end - start + 1 - count) * Columns;
        if (delta > 0)
        {
            if (keepHistory)
                for (int y = start; y < start + count; y++)
                    SaveRow(y);
            Array.Copy(cells, (start + count) * Columns, cells, start * Columns, moved);
            Array.Copy(wrapped, start + count, wrapped, start, end - start + 1 - count);
            Array.Clear(wrapped, end + 1 - count, count);
            Erase((end + 1 - count) * Columns, count * Columns);
        }
        else
        {
            Array.Copy(cells, start * Columns, cells, (start + count) * Columns, moved);
            Array.Copy(wrapped, start, wrapped, start + count, end - start + 1 - count);
            Array.Clear(wrapped, start, count);
            Erase(start * Columns, count * Columns);
        }
    }

    private void SaveCursor() => (savedRow, savedColumn) = (row, column);

    private void RestoreCursor()
    {
        row = Math.Clamp(savedRow, 0, Rows - 1);
        column = Math.Clamp(savedColumn, 0, Columns - 1);
        wrapPending = false;
    }

    private void SetAlternate(bool enabled)
    {
        LeavePrompt();
        if (enabled && primary is null)
        {
            primary = new(cells, row, column, style, scrollOffset, wrapPending,
                savedRow, savedColumn, marginTop, marginBottom, originMode, wrapped);
            cells = new Cell[Rows, Columns];
            wrapped = new bool[Rows];
            row = column = scrollOffset = savedRow = savedColumn = marginTop = 0;
            marginBottom = null;
            originMode = false;
            wrapPending = false;
            style = default;
        }
        else if (!enabled && primary is { } buffer)
        {
            int rows = Rows;
            int columns = Columns;
            primary = null;
            (cells, row, column, style, scrollOffset, wrapPending, savedRow, savedColumn, marginTop, marginBottom, originMode, wrapped) =
                (buffer.Cells, buffer.Row, buffer.Column, buffer.Style, buffer.ScrollOffset, buffer.WrapPending,
                    buffer.SavedRow, buffer.SavedColumn, buffer.MarginTop, buffer.MarginBottom, buffer.OriginMode, buffer.Wrapped);
            Resize(columns, rows);
        }
    }

    private void ApplySequence(char command)
    {
        // The Windows cooked-read popup saves and restores text attributes around each row.
        if (parameters.Length == 1 && parameters[0] == '#' && command is '{' or '}')
        {
            if (command == '{' && savedStyles.Count < 10)
                savedStyles.Push(style);
            else if (command == '}' && savedStyles.TryPop(out var saved))
                style = saved;
            return;
        }
        string[] arguments = parameters.ToString().Split(';');
        if (arguments[0].StartsWith('?'))
        {
            if (command is 'h' or 'l')
            {
                bool enabled = command == 'h';
                arguments[0] = arguments[0][1..];
                foreach (string argument in arguments)
                {
                    switch (argument)
                    {
                        case "1": applicationCursor = enabled; break;
                        case "6":
                            originMode = enabled;
                            row = originMode ? marginTop : 0;
                            column = 0;
                            wrapPending = false;
                            break;
                        case "25": cursorVisible = enabled; break;
                        case "9":
                        case "1000":
                        case "1002":
                        case "1003":
                            int modeNumber = int.Parse(argument, CultureInfo.InvariantCulture);
                            if (enabled || MouseMode == modeNumber)
                                MouseMode = enabled ? modeNumber : 0;
                            break;
                        case "1006": SgrMouse = enabled; break;
                        case "47":
                        case "1047":
                        case "1049": SetAlternate(enabled); break;
                        case "1048":
                            if (enabled) SaveCursor(); else RestoreCursor();
                            break;
                        case "2004": BracketedPaste = enabled; break;
                    }
                }
            }
            return;
        }

        if (command == 'm')
        {
            ApplyStyle(arguments);
            return;
        }

        int first = int.TryParse(arguments[0], out int number) ? Math.Clamp(number, 0, 9999) : 0;
        if (command == 'c' && arguments[0] is "" or "0")
        {
            replies.Append("\x1b[?1;2c");
            return;
        }
        if (command == 'n')
        {
            if (first == 5)
                replies.Append("\x1b[0n");
            else if (first == 6)
            {
                int reportRow = row - (originMode ? marginTop : 0) + 1;
                replies.Append(CultureInfo.InvariantCulture, $"\x1b[{reportRow};{column + 1}R");
            }
            return;
        }

        int count = Math.Max(1, first);
        int topLimit = originMode ? marginTop : 0;
        int bottomLimit = originMode ? BottomMargin : Rows - 1;
        switch (command)
        {
            case 'A': row = Math.Clamp(row - count, topLimit, bottomLimit); break;
            case 'B': row = Math.Clamp(row + count, topLimit, bottomLimit); break;
            case 'E': row = Math.Clamp(row + count, topLimit, bottomLimit); column = 0; break;
            case 'F': row = Math.Clamp(row - count, topLimit, bottomLimit); column = 0; break;
            case 'C': column = Math.Min(Columns - 1, column + count); break;
            case 'D': column = Math.Max(0, column - count); break;
            case 'd': row = Math.Min(bottomLimit, topLimit + count - 1); break;
            case '`':
            case 'G': column = Math.Min(Columns - 1, count - 1); break;
            case 'H':
            case 'f':
                row = Math.Min(bottomLimit, topLimit + count - 1);
                column = arguments.Length > 1 && int.TryParse(arguments[1], out int target)
                    ? Math.Clamp(target, 1, Columns) - 1 : 0;
                break;
            case 's': SaveCursor(); break;
            case 'u': RestoreCursor(); break;
            case 'r':
                int top = count - 1;
                int bottom = arguments.Length > 1 && int.TryParse(arguments[1], out int last) && last > 0
                    ? Math.Min(last, Rows) - 1 : Rows - 1;
                if (top < bottom)
                {
                    marginTop = top;
                    marginBottom = bottom;
                    row = originMode ? marginTop : 0;
                    column = 0;
                }
                break;
            case 'S': ShiftRows(marginTop, BottomMargin, count); break;
            case 'T': ShiftRows(marginTop, BottomMargin, -count); break;
            case 'L' when row >= marginTop && row <= BottomMargin: ShiftRows(row, BottomMargin, -count); break;
            case 'M' when row >= marginTop && row <= BottomMargin: ShiftRows(row, BottomMargin, count); break;
            case 'P':
            case '@':
                int offset = row * Columns + column;
                int amount = Math.Min(count, Columns - column);
                int remaining = Columns - column - amount;
                if (command == 'P')
                {
                    Array.Copy(cells, offset + amount, cells, offset, remaining);
                    Erase(offset + remaining, amount);
                }
                else
                {
                    Array.Copy(cells, offset, cells, offset + amount, remaining);
                    Erase(offset, amount);
                }
                break;
            case 'X':
                Erase(row * Columns + column, Math.Min(count, Columns - column));
                break;
            case 'J' when first == 3 && primary is null:
                Array.Clear(history);
                Array.Clear(historyWrapped);
                historyStart = historyCount = scrollOffset = 0;
                if (primary is null)
                    MoveCommandMarks(mark => (mark.Row, mark.Column), 0, Rows);
                break;
            case 'J' when first <= 2:
                int position = row * Columns + column;
                int start = first == 0 ? position : 0;
                int end = first == 1 ? position + 1 : cells.Length;
                Erase(start, end - start);
                break;
            case 'K' when first <= 2:
                int lineStart = first == 0 ? column : 0;
                int lineEnd = first == 1 ? column + 1 : Columns;
                Erase(row * Columns + lineStart, lineEnd - lineStart);
                break;
            default: return;
        }
        wrapPending = false;
    }

    private void ApplyStyle(string[] arguments)
    {
        for (int i = 0; i < arguments.Length; i++)
        {
            string[]? parts = arguments[i].Contains(':') ? arguments[i].Split(':') : null;
            string parameter = parts is null ? arguments[i] : parts[0];
            if (!int.TryParse(parameter.Length == 0 ? "0" : parameter, out int code))
                continue;

            if (code is 38 or 48 or 58)
            {
                int? color;
                if (parts is not null)
                    color = ParseExtendedColor(parts.AsSpan(1), colon: true);
                else
                {
                    int size = i + 1 < arguments.Length ? arguments[i + 1] switch
                    {
                        "5" => 2, "2" => 4, _ => 1
                    } : 0;
                    int count = Math.Min(size, arguments.Length - i - 1);
                    color = ParseExtendedColor(arguments.AsSpan(i + 1, count), colon: false);
                    i += count;
                }

                if (color is not null)
                    style = code switch
                    {
                        38 => style with { Foreground = color },
                        48 => style with { Background = color },
                        _ => style
                    };
                continue;
            }

            style = code switch
            {
                0 => default,
                1 => style with { Bold = true },
                22 => style with { Bold = false },
                4 or 21 => style with { Underline = true },
                24 => style with { Underline = false },
                7 => style with { Reverse = true },
                27 => style with { Reverse = false },
                >= 30 and <= 37 => style with { Foreground = code - 30 },
                39 => style with { Foreground = null },
                >= 40 and <= 47 => style with { Background = code - 40 },
                49 => style with { Background = null },
                >= 90 and <= 97 => style with { Foreground = code - 90 + 8 },
                >= 100 and <= 107 => style with { Background = code - 100 + 8 },
                _ => style
            };
        }
    }

    private static int? ParseExtendedColor(ReadOnlySpan<string> parts, bool colon)
    {
        if (parts.Length == 2 && parts[0] == "5" && byte.TryParse(parts[1], out byte index))
            return index;
        int start = colon && parts.Length == 5 ? 2 : 1;
        if (parts.Length == start + 3 && parts[0] == "2"
            && byte.TryParse(parts[start], out byte red) && byte.TryParse(parts[start + 1], out byte green)
            && byte.TryParse(parts[start + 2], out byte blue))
            return 0x1000000 | red << 16 | green << 8 | blue;
        return null;
    }

    private void Erase(int start, int count)
    {
        if (count == 0)
            return;

        int fullStart = (start + Columns - 1) / Columns;
        int fullEnd = (start + count) / Columns;
        if (fullEnd > fullStart)
            Array.Clear(wrapped, fullStart, fullEnd - fullStart);

        ClearGlyphAt(start / Columns, start % Columns);
        int last = start + count - 1;
        ClearGlyphAt(last / Columns, last % Columns);
        if (style.Background is null)
        {
            Array.Clear(cells, start, count);
            return;
        }

        var blank = new Cell(" ", new TerminalStyle(null, style.Background, false));
        for (int index = start; index < start + count; index++)
            cells[index / Columns, index % Columns] = blank;
    }
}

internal readonly record struct TerminalStyle(int? Foreground, int? Background, bool Bold, bool Underline = false, bool Reverse = false);
