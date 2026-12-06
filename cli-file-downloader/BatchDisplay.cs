using System.Runtime.InteropServices;
using System.Text;

internal static partial class Program
{
    private sealed class BatchDisplay : IDisposable
    {
        private const string Esc = "\x1b[";
        private readonly object _gate = new();
        private readonly Row[] _rows;
        private readonly string _title;
        private readonly long _started = Environment.TickCount64;
        private readonly Timer _timer;
        private readonly nint _handle;
        private readonly uint _originalMode;
        private string[] _lastLines = [];
        private int _lastWidth;
        private bool _closed;

        private sealed class Row(DownloadJob job)
        {
            public readonly string Name = job.FileName;
            public long Done = job.DurableBytes;
            public long? Total = job.TotalBytes;
            public string Status = "Queued";
            public double? Speed;
            public int? Result;
        }

        public static BatchDisplay? TryOpen(List<DownloadJob> jobs, bool parallel)
        {
            if (!Ui.IsTerminal) return null;
            nint handle = 0;
            uint originalMode = 0;
            if (OperatingSystem.IsWindows())
            {
                const uint virtualTerminalProcessing = 0x0004;
                nint stdout = GetStdHandle(-11);
                if (GetConsoleMode(stdout, out originalMode) == 0) return null;
                if ((originalMode & virtualTerminalProcessing) == 0)
                {
                    if (SetConsoleMode(stdout, originalMode | virtualTerminalProcessing) == 0) return null;
                    handle = stdout;
                }
            }
            return new BatchDisplay(jobs, parallel, handle, originalMode);
        }

        private BatchDisplay(List<DownloadJob> jobs, bool parallel, nint handle, uint originalMode)
        {
            _rows = jobs.Select(job => new Row(job)).ToArray();
            _title = parallel ? "Resume all / Parallel" : "Resume all / Sequential";
            _handle = handle;
            _originalMode = originalMode;
            // An alternate screen gives every row an address independent of scrollback.
            Console.Write(Esc + "?1049h" + Esc + "?25l");
            _timer = new Timer(_ => Paint(), null, Timeout.Infinite, Timeout.Infinite);
            Paint();
            _timer.Change(200, 200);
        }

        public void Status(int index, string text)
        {
            var row = _rows[index];
            lock (row)
            {
                row.Status = text;
                row.Speed = null;
            }
        }

        public void Progress(int index, long done, long? total, double speed)
        {
            var row = _rows[index];
            lock (row)
            {
                row.Done = done;
                row.Total = total;
                row.Speed = speed;
            }
        }

        public void Finish(int index, int result)
        {
            var row = _rows[index];
            lock (row)
            {
                row.Result = result;
                row.Speed = null;
                row.Status = result switch
                {
                    0 => "Completed",
                    3 => "Active in another session",
                    130 when row.Status == "Queued" => "Pending",
                    _ => row.Status
                };
            }
        }

        private void Paint()
        {
            lock (_gate)
            {
                if (_closed) return;
                try
                {
                    int width = Math.Max(1, Ui.Width - 1);
                    int height = Console.WindowHeight;
                    if (height <= 0) height = 24;
                    int pageSize = Math.Max(1, height - 2);
                    int pages = (_rows.Length - 1) / pageSize + 1;
                    int page = (int)((Environment.TickCount64 - _started) / 6000 % pages);
                    int start = page * pageSize;
                    int count = Math.Min(pageSize, _rows.Length - start);
                    var lines = new List<string>(count + 2);
                    if (height >= 3) lines.Add(Clip(_title, width));
                    for (int i = start; i < start + count; i++)
                        lines.Add(FormatRow(i, width, live: true));
                    if (height >= 2)
                    {
                        string pageInfo = pages > 1 ? $"Page {page + 1}/{pages}   " : "";
                        lines.Add(Clip(pageInfo + "Ctrl+C to save and exit", width));
                    }

                    // Repaint changed lines in one write. No transfer writes directly to this screen.
                    var frame = new StringBuilder();
                    bool resized = _lastWidth != width || _lastLines.Length != lines.Count;
                    if (resized) frame.Append(Esc + "2J");
                    for (int i = 0; i < lines.Count; i++)
                    {
                        if (!resized && _lastLines[i] == lines[i]) continue;
                        frame.Append(Esc).Append(i + 1).Append(";1H").Append(lines[i]).Append(Esc + "K");
                    }
                    if (frame.Length > 0) Console.Write(frame.ToString());
                    _lastLines = lines.ToArray();
                    _lastWidth = width;
                }
                catch (IOException) { /* A temporarily unavailable console must not interrupt transfers. */ }
            }
        }

        private string FormatRow(int index, int width, bool live)
        {
            var row = _rows[index];
            lock (row)
            {
                int barWidth = width >= 56 ? 12 : width >= 32 ? 6 : 3;
                int nameWidth = Math.Clamp(width / 3, 4, 32);
                string name = Clip($"[{index + 1}] {row.Name}", nameWidth, pad: true);
                double? percent = row.Result == 0 ? 100 : row.Total is long size ? Percent(row.Done, size) : null;
                string bar = percent is double known
                    ? Ui.Bar(known, barWidth)
                    : "[" + "?".PadLeft(barWidth / 2 + 1).PadRight(barWidth) + "]";
                string value = percent is double p ? $"{p,5:F1}%" : "    --";
                string prefix = $"{name}  {bar} {value}  ";
                string details = row.Status;
                if (row.Speed is double speed)
                {
                    string rate = $"{speed / 1048576:F1} MiB/s";
                    int room = width - nameWidth - bar.Length - value.Length - 5;
                    if (row.Total is long total)
                    {
                        details = rate;
                        string eta = "  ETA " + ProgressDisplay.Eta(total - row.Done, speed);
                        if (details.Length + eta.Length <= room) details += eta;
                        string bytes = $"  {Amount(row.Done)} / {Amount(total)}";
                        if (details.Length + bytes.Length <= room) details += bytes;
                    }
                    else details = $"{Amount(row.Done)}  {rate}";
                }

                // Preserve the full error in scrollback once the live display closes.
                string line = !live && row.Result == 1
                    ? prefix + Clip(details, int.MaxValue)
                    : Clip(prefix + details, width);
                if (!live || !Ui.UseColor) return line;
                string color = row.Result switch { 0 => "32", null => "36", _ => "33" };
                return Esc + color + "m" + line + Esc + "0m";
            }
        }

        // Give non-ASCII scalars a conservative two-cell budget and keep control
        // characters from file names and HTTP messages out of cursor-addressed rows.
        private static string Clip(string text, int cells, bool pad = false)
        {
            var clipped = new StringBuilder();
            foreach (var rune in text.EnumerateRunes())
            {
                bool control = Rune.IsControl(rune);
                int size = rune.IsAscii || control ? 1 : 2;
                if (size > cells) break;
                if (control) clipped.Append(' ');
                else if (rune.IsAscii) clipped.Append((char)rune.Value);
                else clipped.Append(rune.ToString());
                cells -= size;
            }
            if (pad) clipped.Append(' ', cells);
            return clipped.ToString();
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _closed = true;
                _timer.Dispose();
                try { Console.Write(Esc + "0m" + Esc + "?25h" + Esc + "?1049l"); }
                finally
                {
                    if (_handle != 0) SetConsoleMode(_handle, _originalMode);
                }
                int width = Math.Max(1, Ui.Width - 1);
                for (int i = 0; i < _rows.Length; i++) Console.WriteLine(FormatRow(i, width, live: false));
            }
        }

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern nint GetStdHandle(int standardHandle);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern int GetConsoleMode(nint handle, out uint mode);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern int SetConsoleMode(nint handle, uint mode);
    }
}
