internal static partial class Program
{
    private static async Task<int> RunMenuAsync(StateStore store, string root)
    {
        Ui.Heading("Resilient Downloader");
        Console.WriteLine($"  Saved jobs in {root}");
        while (!Shutdown.IsCancellationRequested)
        {
            var jobs = store.Load();
            Ui.Heading($"Download queue ({jobs.Count})");
            if (jobs.Count == 0) Console.WriteLine("  No unfinished downloads.");
            for (int i = 0; i < jobs.Count; i++)
            {
                var job = jobs[i];
                bool active = store.IsActive(job);
                Ui.Write($"  [{i + 1}] ", ConsoleColor.Cyan);
                Console.WriteLine(job.FileName);
                Ui.Write(active ? "      Active" : "      Paused", active ? ConsoleColor.Green : ConsoleColor.Yellow);
                if (job.TotalBytes is long size)
                {
                    double percent = Percent(job.DurableBytes, size);
                    Console.WriteLine($"   {Ui.Bar(percent)} {percent:F1}%   {Amount(job.DurableBytes)} / {Amount(size)}");
                }
                else Console.WriteLine($"   {Amount(job.DurableBytes)} saved");
                Console.WriteLine($"      {job.FinalPath}");
                if (job.ReadyToCommit) Console.WriteLine("      Ready to rename");
            }

            Console.WriteLine();
            Ui.Key("N", "New download");
            if (jobs.Count > 0) Ui.Key("A", "Resume all");
            Ui.Key("Q", "Quit");
            Console.WriteLine();
            Ui.Prompt(jobs.Count > 0 ? "Choose a job number or action" : "Choose an action");
            string? input = Console.ReadLine()?.Trim().ToUpperInvariant();
            if (input is null or "Q") break;
            if (input == "N")
            {
                Ui.Heading("New download");
                try
                {
                    var job = CreateJob(store);
                    if (job is not null) await RunDownloadAsync(job, store);
                }
                catch (DownloadBusyException ex)
                {
                    Ui.Line(ex.Message, ConsoleColor.Yellow);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    Ui.Line($"Could not create download: {ex.Message}", ConsoleColor.Yellow);
                }
            }
            else if (input == "A" && jobs.Count > 0)
            {
                if (ChooseParallelMode() is bool parallel)
                    await ResumeAllAsync(jobs, store, parallel);
            }
            else if (int.TryParse(input, out int index) && index >= 1 && index <= jobs.Count)
            {
                await RunDownloadAsync(jobs[index - 1], store);
            }
            else Ui.Line("  Choose one of the actions shown above.", ConsoleColor.Yellow);
        }
        return Shutdown.IsCancellationRequested ? 130 : 0;
    }

    private static bool? ChooseParallelMode()
    {
        Ui.Heading("Resume all");
        Ui.Key("S", "Sequential / one at a time (default)");
        Console.WriteLine();
        Ui.Key("P", "Parallel / all at once");
        Console.WriteLine();
        Ui.Key("B", "Back to queue");
        Console.WriteLine();
        while (true)
        {
            Ui.Prompt("Choose a mode [S]");
            switch (Console.ReadLine()?.Trim().ToUpperInvariant())
            {
                case "":
                case "S": return false;
                case "P": return true;
                case "B":
                case null: return null;
                default: Ui.Line("  Enter S, P or B.", ConsoleColor.Yellow); break;
            }
        }
    }

    private static void PrintUsage()
    {
        Ui.Heading("Resilient Downloader");
        Console.WriteLine("  cli-file-downloader [command]");
        Ui.Heading("Commands");
        Ui.Command("(no arguments)", "Open the interactive queue");
        Ui.Command("download <url> <directory>", "Start or resume a download");
        Ui.Command("list [--status]", "List saved jobs as tab-separated rows");
        Ui.Command("resume <job-id>", "Resume one saved job");
        Ui.Command("resume all [--sequential]", "Resume one job at a time (default)");
        Ui.Command("resume all --parallel", "Resume all idle jobs at once");
        Ui.Command("--help", "Show command help");
        Ui.Heading("Exit codes");
        Console.WriteLine("  0  Success             3    Already active");
        Console.WriteLine("  1  Failed or paused    130  Interrupted");
        Console.WriteLine("  2  Invalid arguments");
    }

    // A numbered label also distinguishes files with the same name in different folders.
    private sealed class TransferOutput(string? label = null, BatchDisplay? display = null, int index = 0)
    {
        private readonly string _prefix = label is null ? "" : label + "  |  ";
        public bool IsParallel => _prefix.Length != 0;
        public int PrefixWidth => _prefix.Length;

        public bool HasLiveRow => display is not null;
        public void Progress(long done, long? total, double speed, int received) =>
            display?.Progress(index, done, total, speed, received);
        public void Saved(DownloadJob job) =>
            display?.Progress(index, job.DurableBytes, job.TotalBytes, null, 0);

        public void Line(string text, ConsoleColor? color = null, string? status = null)
        {
            if (display is null) Ui.Line(_prefix + text, color);
            else display.Status(index, status ?? text);
        }

        public void Error(string text)
        {
            display?.Status(index, "Failed: " + text);
            if (display is null || Console.IsErrorRedirected) Console.Error.WriteLine(_prefix + text);
        }
    }

    private static class Ui
    {
        private static readonly object OutputLock = new();
        public static readonly bool IsTerminal = !Console.IsOutputRedirected &&
            Environment.GetEnvironmentVariable("TERM") != "dumb";
        public static readonly bool UseColor = IsTerminal &&
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));

        public static int Width
        {
            get
            {
                if (!IsTerminal) return 80;
                try
                {
                    int width = Console.WindowWidth;
                    return width > 0 ? width : 80;
                }
                catch (IOException) { return 80; }
            }
        }

        public static void Write(string text, ConsoleColor? color = null)
        {
            lock (OutputLock)
            {
                if (!UseColor || color is null)
                {
                    Console.Write(text);
                    return;
                }
                ConsoleColor previous = Console.ForegroundColor;
                Console.ForegroundColor = color.Value;
                try { Console.Write(text); }
                finally { Console.ForegroundColor = previous; }
            }
        }

        public static void Line(string text, ConsoleColor? color = null) =>
            Write(text + Environment.NewLine, color);

        public static void Heading(string text)
        {
            Console.WriteLine();
            Line("  " + text, ConsoleColor.Cyan);
            Console.WriteLine("  " + new string('-', text.Length));
        }

        public static void Prompt(string label) => Write($"  {label}: ", ConsoleColor.Cyan);

        public static void Key(string key, string action)
        {
            Write($"  [{key}] ", ConsoleColor.Cyan);
            Console.Write(action);
        }

        public static void Command(string syntax, string description)
        {
            if (Width < 72)
            {
                Line("  " + syntax, ConsoleColor.Cyan);
                Console.WriteLine("      " + description);
                return;
            }
            Write($"  {syntax,-28}", ConsoleColor.Cyan);
            Console.WriteLine(description);
        }

        public static string Bar(double? percent, int width = 12)
        {
            if (percent is null) return "[" + "?".PadLeft(width / 2 + 1).PadRight(width) + "]";
            int filled = (int)(percent.Value * width / 100);
            return "[" + new string('#', filled) + new string('-', width - filled) + "]";
        }
    }
}
