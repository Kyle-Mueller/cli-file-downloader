#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;

// Resilient Downloader - .NET 11, Windows. No NuGet dependencies.
internal static partial class Program
{
    private const int BufferSize = 1024 * 1024;
    private const long CheckpointBytes = 32L * 1024 * 1024;
    private static readonly TimeSpan CheckpointInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(30);
    private static readonly CancellationTokenSource Shutdown = new();
    private static int _activeOperations;

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, // Refresh signed CDN URLs on every attempt.
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 1 && args[0] is "--help" or "-h" or "help")
        {
            PrintUsage();
            return 0;
        }
        Console.CancelKeyPress += (_, e) =>
        {
            if (Volatile.Read(ref _activeOperations) == 0) return;
            e.Cancel = true;
            Shutdown.Cancel();
        };
        try
        {
            string root = Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData),
                "ResilientDownloader", ".download-state");
            string? customState = Environment.GetEnvironmentVariable("CLI_FILE_DOWNLOADER_STATE_DIR");
            if (!string.IsNullOrWhiteSpace(customState))
            {
                if (!Path.IsPathFullyQualified(customState))
                {
                    Console.Error.WriteLine("CLI_FILE_DOWNLOADER_STATE_DIR must be an absolute path.");
                    return 2;
                }
                root = Path.GetFullPath(customState);
            }
            var store = new StateStore(root);
            Directory.CreateDirectory(root);
            if (args.Length != 0) return await RunCommandAsync(args, store);

            return await RunMenuAsync(store, root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not access local download state.\n{ex.Message}");
            return 1;
        }
        finally { Http.Dispose(); }
    }

    private static async Task<int> RunCommandAsync(string[] args, StateStore store)
    {
        var jobs = store.Load();
        if (args[0].Equals("list", StringComparison.OrdinalIgnoreCase) &&
            (args.Length == 1 || (args.Length == 2 && args[1] == "--status")))
        {
            foreach (var job in jobs)
            {
                string line = $"{job.Id}\t{job.DurableBytes}\t{job.TotalBytes?.ToString() ?? "-"}\t{job.FinalPath}";
                if (args.Length == 2) line += store.IsActive(job) ? "\tactive" : "\tpaused";
                Console.WriteLine(line);
            }
            return 0;
        }
        if (args.Length == 3 && args[0].Equals("download", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var job = CreateJob(store, args[1], args[2], nonInteractive: true);
                return job is null ? 1 : await RunDownloadAsync(job, store);
            }
            catch (DownloadBusyException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 3;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }
        if (args.Length >= 2 && args[0].Equals("resume", StringComparison.OrdinalIgnoreCase))
        {
            if (args[1].Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                string mode = args.Length == 2 ? "--sequential" : args[2];
                if (args.Length > 3 || mode is not ("--sequential" or "--parallel"))
                {
                    Console.Error.WriteLine("Use resume all [--sequential | --parallel].");
                    return 2;
                }
                return await ResumeAllAsync(jobs, store, parallel: mode == "--parallel");
            }
            if (args.Length != 2)
            {
                Console.Error.WriteLine("Use resume <job-id>, or specify a mode with resume all.");
                return 2;
            }
            var selected = jobs.FirstOrDefault(j => j.Id.Equals(args[1], StringComparison.OrdinalIgnoreCase));
            if (selected is null)
            {
                Console.Error.WriteLine("Download ID not found. Use the list command.");
                return 2;
            }
            return await RunDownloadAsync(selected, store);
        }
        PrintUsage();
        return 2;
    }

    private static async Task<int> ResumeAllAsync(List<DownloadJob> jobs, StateStore store, bool parallel)
    {
        if (jobs.Count == 0)
        {
            if (!Console.IsOutputRedirected) Console.WriteLine("No unfinished downloads.");
            return 0;
        }

        Ui.Heading(parallel ? "Resume all / Parallel" : "Resume all / Sequential");
        int[] results;
        // Keep Ctrl+C cooperative from the first screen paint through terminal restoration.
        Interlocked.Increment(ref _activeOperations);
        try
        {
            using var display = BatchDisplay.TryOpen(jobs, parallel);
            async Task<int> RunJob(int i)
            {
                string? label = parallel ? $"[{i + 1}] {jobs[i].FileName}" : null;
                int code = await RunDownloadAsync(jobs[i], store, new TransferOutput(label, display, i));
                display?.Finish(i, code);
                return code;
            }

            if (parallel)
            {
                if (display is null) Console.WriteLine("  Press Ctrl+C to save progress and exit.");
                // Opening a mapped drive can block before the first await.
                results = await Task.WhenAll(Enumerable.Range(0, jobs.Count).Select(i => Task.Run(() => RunJob(i))));
            }
            else
            {
                var finished = new List<int>();
                for (int i = 0; i < jobs.Count && !Shutdown.IsCancellationRequested; i++)
                    finished.Add(await RunJob(i));
                results = finished.ToArray();
            }
        }
        finally { Interlocked.Decrement(ref _activeOperations); }

        int completed = results.Count(code => code == 0);
        int skipped = results.Count(code => code == 3);
        int failed = results.Count(code => code == 1);
        int interrupted = jobs.Count - completed - skipped - failed;
        Ui.Heading("Resume summary");
        Console.WriteLine($"  {completed} completed   {skipped} already active   {failed} failed or paused" +
            (interrupted > 0 ? $"   {interrupted} interrupted or pending" : ""));
        return Shutdown.IsCancellationRequested ? 130 : failed > 0 ? 1 : 0;
    }

    private static DownloadJob? CreateJob(StateStore store,
        string? inputUrl = null, string? inputDirectory = null, bool nonInteractive = false)
    {
        if (!nonInteractive) Ui.Prompt("File URL");
        string? text = nonInteractive ? inputUrl?.Trim() : Console.ReadLine()?.Trim();
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || !IsHttp(uri) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            Console.WriteLine("Enter an HTTP or HTTPS URL without embedded credentials.");
            return null;
        }
        uri = NormalizeUrl(uri);
        string fileName = Uri.UnescapeDataString(uri.Segments.LastOrDefault() ?? "");
        if (!ValidFileName(fileName))
        {
            if (nonInteractive)
            {
                Console.Error.WriteLine("The URL must end in a valid Windows file name.");
                return null;
            }
            Ui.Prompt("Local file name");
            fileName = Console.ReadLine()?.Trim() ?? "";
            if (!ValidFileName(fileName))
            {
                Console.WriteLine("Invalid Windows file name.");
                return null;
            }
        }
        if (!nonInteractive) Ui.Prompt("Destination folder");
        string? directory = (nonInteractive ? inputDirectory : Console.ReadLine())?.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(directory)) return null;
        directory = Environment.ExpandEnvironmentVariables(directory);
        if (!Path.IsPathFullyQualified(directory))
        {
            Console.WriteLine("Enter an absolute folder path, such as Z:\\AI\\GPT\\models.");
            return null;
        }
        directory = Path.GetFullPath(directory);
        var job = new DownloadJob
        {
            Id = Guid.NewGuid().ToString("N"), Url = uri.AbsoluteUri,
            DirectoryPath = directory, FileName = fileName, CreatedUtc = DateTimeOffset.UtcNow
        };
        // A fresh snapshot under the destination lease prevents two sessions
        // from registering independent jobs for the same path.
        using var registrationLease = store.TryAcquireTarget(job.FinalPath);
        if (registrationLease is null) throw new DownloadBusyException(job.FinalPath);
        var existing = store.Load().FirstOrDefault(j => StateStore.SameTarget(j.FinalPath, job.FinalPath));
        if (existing is not null)
        {
            if (nonInteractive && string.Equals(existing.Url, job.Url, StringComparison.Ordinal))
                return existing;
            Console.WriteLine("A saved download already targets this file. Resume the existing job instead.");
            return null;
        }
        if (File.Exists(job.FinalPath))
        {
            Console.WriteLine("The destination file already exists. It will not be overwritten.");
            return null;
        }
        // Persist the job before touching the destination (which may be offline).
        store.Save(job);
        Console.WriteLine($"Download URL: {job.Url}");
        return job;
    }

    private static Uri NormalizeUrl(Uri uri)
    {
        var builder = new UriBuilder(uri) { Fragment = "" };
        if (IsHub(uri))
        {
            string[] parts = uri.AbsolutePath.Split('/');
            int kindOffset = parts.Length > 1 && (parts[1] is "datasets" or "spaces") ? 1 : 0;
            int marker = 3 + kindOffset;
            if (parts.Length > marker + 2 && parts[marker] == "blob")
            {
                parts[marker] = "resolve";
                builder.Path = string.Join('/', parts);
            }
        }
        return builder.Uri;
    }

    private static bool IsHttp(Uri uri) => uri.Scheme is "http" or "https";
    private static bool IsHub(Uri uri) => uri.Scheme == "https" && uri.IsDefaultPort &&
        uri.Host.Equals("huggingface.co", StringComparison.OrdinalIgnoreCase);

    private static bool ValidFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.EndsWith('.') ||
            name.EndsWith(' ') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Contains('/') || name.Contains('\\')) return false;
        string first = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (first is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return false;
        return !(first.Length == 4 && (first.StartsWith("COM") || first.StartsWith("LPT")) &&
            "0123456789\u00b9\u00b2\u00b3".Contains(first[3]));
    }

    private static async Task<int> RunDownloadAsync(DownloadJob job, StateStore store, TransferOutput? output = null)
    {
        output ??= new TransferOutput();
        Interlocked.Increment(ref _activeOperations);
        try
        {
            if (Shutdown.IsCancellationRequested) return 130;
            // Keep the lease for the entire transfer, including every retry and
            // final rename. The OS releases the handle on process exit/crash.
            using var lease = store.TryAcquireTarget(job.FinalPath);
            if (lease is null)
            {
                output.Line($"Skipping {job.FileName}: already active in another session.", ConsoleColor.Yellow);
                return 3;
            }

            // The menu snapshot may be stale. Never resume with a checkpoint
            // read before obtaining ownership of the destination.
            var current = store.Reload(job);
            if (current is null)
            {
                if (File.Exists(job.FinalPath))
                {
                    output.Line($"Already completed: {job.FinalPath}", ConsoleColor.Green);
                    return 0;
                }
                output.Error($"Saved job no longer exists: {job.Id}. Refresh the menu.");
                return 1;
            }
            if (!StateStore.SameTarget(current.FinalPath, job.FinalPath))
            {
                output.Error("Saved job destination changed. Refresh the menu.");
                return 1;
            }
            return await RunOwnedDownloadAsync(current, store, output);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or NotSupportedException)
        {
            output.Error($"Could not access download state: {ex.Message}");
            return 1;
        }
        finally { Interlocked.Decrement(ref _activeOperations); }
    }

    private static async Task<int> RunOwnedDownloadAsync(DownloadJob job, StateStore store, TransferOutput output)
    {
        CancellationToken ct = Shutdown.Token;
        output.Saved(job);
        output.Line($"Downloading to {job.FinalPath}", ConsoleColor.Cyan, status: "Connecting");
        if (!output.IsParallel && !output.HasLiveRow) output.Line("Press Ctrl+C to save progress and exit.");
        int failures = 0;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                long before = job.DurableBytes;
                try
                {
                    if (await AttemptAsync(job, store, output, ct))
                    {
                        output.Line($"Completed: {job.FinalPath}", ConsoleColor.Green);
                        return 0;
                    }
                    // A valid short range or a safe restart, not a network failure.
                    failures = 0;
                }
                catch (StopDownloadException ex)
                {
                    output.Line($"Download paused: {ex.Message}", ConsoleColor.Yellow);
                    return 1;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && IsRetryable(ex))
                {
                    output.Saved(job);
                    if (job.DurableBytes > before) failures = 0;
                    failures = Math.Min(failures + 1, 6);
                    TimeSpan delay = TimeSpan.FromSeconds(Math.Min(60, 1 << failures));
                    if (ex is RetryDownloadException retry && retry.RetryAfter is TimeSpan after && after > delay)
                        delay = after > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : after;
                    output.Line($"Retrying in {delay.TotalSeconds:F0}s. {Amount(job.DurableBytes)} saved. {ex.Message}", ConsoleColor.Yellow);
                    await Task.Delay(delay, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            output.Line($"Stopped. Last saved checkpoint: {Amount(job.DurableBytes)}.", ConsoleColor.Yellow);
            return 130;
        }
        catch (Exception ex) when (ct.IsCancellationRequested && IsRetryable(ex))
        {
            output.Line($"Stopped after an I/O error: {ex.Message}. The last successful checkpoint is retained.", ConsoleColor.Yellow);
            return 130;
        }
        finally { output.Saved(job); }
    }

    private static bool IsRetryable(Exception ex) => ex is HttpRequestException or IOException or
        UnauthorizedAccessException or TimeoutException or OperationCanceledException or RetryDownloadException;

    // Returns true only after the final file has been committed and its job removed.
    private static async Task<bool> AttemptAsync(DownloadJob job, StateStore store, TransferOutput output, CancellationToken ct)
    {
        Directory.CreateDirectory(job.DirectoryPath);
        Directory.CreateDirectory(job.PartDirectory);
        if (File.Exists(job.FinalPath))
        {
            // Recover from a crash after the rename, before deleting the JSON state.
            if (job.ReadyToCommit && !File.Exists(job.PartPath) && job.TotalBytes is long total &&
                new FileInfo(job.FinalPath).Length == total)
            {
                store.Delete(job);
                return true;
            }
            throw new StopDownloadException("The final file already exists. Move it elsewhere before resuming; it will not be overwritten.");
        }

        await using (var file = new FileStream(job.PartPath, new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.Read,
            BufferSize = 1, Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        }))
        {
            // The JSON records only data flushed to disk. Discard any uncommitted tail
            // after power loss, or restart if the previously committed prefix is missing.
            if (file.Length < job.DurableBytes ||
                (job.TotalBytes is long expected && job.DurableBytes > expected))
            {
                output.Line("The partial file is shorter than its checkpoint or inconsistent. Restarting safely.");
                Reset(job, store, file, output);
            }
            if (file.Length > job.DurableBytes)
            {
                file.SetLength(job.DurableBytes);
                file.Flush(flushToDisk: true);
            }
            file.Position = job.DurableBytes;

            if (job.TotalBytes is long size && size == job.DurableBytes)
            {
                // All advertised bytes were durably written, including a zero-byte file.
                job.ReadyToCommit = true;
                store.Save(job);
            }
            else
            {
                if (job.DurableBytes > 0 && !HasIdentity(job))
                {
                    output.Line("Server supplied no file validator. Restarting rather than combining unverifiable versions.");
                    Reset(job, store, file, output);
                }
                if (!await TransferAsync(job, store, file, output, ct)) return false;
            }
        }

        ct.ThrowIfCancellationRequested();
        // Close the file before the same-volume rename (important on Windows).
        // Never overwrite an existing model, even if it appeared during the transfer.
        try { File.Move(job.PartPath, job.FinalPath, overwrite: false); }
        catch (IOException) when (File.Exists(job.FinalPath) && File.Exists(job.PartPath))
        {
            throw new StopDownloadException("The final file appeared during download. Move it elsewhere and resume to finalize.");
        }
        store.Delete(job);
        return true;
    }

    private static async Task<bool> TransferAsync(DownloadJob job, StateStore store,
        FileStream file, TransferOutput output, CancellationToken ct)
    {
        long offset = job.DurableBytes;
        var reply = await SendAsync(job, offset, ct);
        using var response = reply.Response;
        int status = (int)response.StatusCode;

        if (status == 416 && offset > 0)
        {
            output.Line("Server rejected the saved byte range. Restarting safely.");
            Reset(job, store, file, output);
            return false;
        }
        if (status is 408 or 425 or 429 || status >= 500 && status <= 599)
        {
            var retry = response.Headers.RetryAfter;
            TimeSpan? delay = retry?.Delta;
            if (delay is null && retry?.Date is DateTimeOffset date) delay = date - DateTimeOffset.UtcNow;
            throw new RetryDownloadException($"HTTP {status} {response.ReasonPhrase}", delay);
        }
        if (status is not (200 or 206))
        {
            string hint = status is 401 or 403 ? " Check access rights; for a private/gated Hugging Face model, set HF_TOKEN." : "";
            throw new StopDownloadException($"HTTP {status} {response.ReasonPhrase}.{hint}");
        }
        if (response.Content.Headers.ContentEncoding.Any(e => !e.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            throw new StopDownloadException("The server returned compressed HTTP content despite requesting identity encoding. Unsafe to resume.");
        if (IsHub(new Uri(job.Url)) && response.Content.Headers.ContentType?.MediaType == "text/html" &&
            !job.FileName.EndsWith(".html", StringComparison.OrdinalIgnoreCase) &&
            !job.FileName.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
            throw new StopDownloadException("Hugging Face returned HTML instead of the requested file. Check the URL and permissions.");

        string? etag = response.Headers.ETag is { IsWeak: false } tag ? tag.ToString() : null;
        DateTimeOffset? modified = response.Content.Headers.LastModified;
        string? hubIdentity = reply.HubIdentity;
        long? totalSize;
        long? endExclusive;

        if (status == 206)
        {
            var range = response.Content.Headers.ContentRange;
            if (range is null || !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) ||
                range.From != offset || range.To is not long last || range.Length is not long total ||
                last < offset || last >= total)
                throw new StopDownloadException("Invalid Content-Range from server. No unverified bytes were appended.");
            long count = last - offset + 1;
            if (response.Content.Headers.ContentLength is long length && length != count)
                throw new StopDownloadException("Content-Length does not match Content-Range.");
            if (offset > 0 && (!SameIdentity(job, hubIdentity, etag, modified) ||
                (job.TotalBytes is long previousTotal && previousTotal != total)))
            {
                output.Line("Remote file identity or size changed. Restarting to avoid a corrupt file.");
                Reset(job, store, file, output);
                return false;
            }
            totalSize = total;
            endExclusive = last + 1;
        }
        else
        {
            if (offset > 0)
            {
                output.Line("Server returned HTTP 200 instead of a partial response. Restarting from byte zero.");
                Reset(job, store, file, output);
                offset = 0;
            }
            totalSize = response.Content.Headers.ContentLength;
            endExclusive = totalSize;
        }

        if (offset == 0)
        {
            job.HubIdentity = hubIdentity;
            job.StrongETag = etag;
            job.LastModified = modified;
        }
        job.TotalBytes = totalSize;
        job.ReadyToCommit = false;
        store.Save(job); // Persist representation metadata before writing any bytes.

        if (offset > 0) output.Line($"Resuming at {Amount(offset)} (byte {offset:N0}).");
        else if (totalSize is long fullSize) output.Line($"File size: {Amount(fullSize)}");
        else output.Line("File size is not provided by the server.");

        byte[] buffer = new byte[BufferSize];
        long safePosition = offset;
        var clock = Stopwatch.StartNew();
        TimeSpan lastCheckpoint = clock.Elapsed;
        var progress = new ProgressDisplay(offset, totalSize, output);
        if (output.HasLiveRow) progress.Show(offset, force: true);
        try
        {
            using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readTimeout.CancelAfter(NetworkTimeout);
            await using Stream source = await response.Content.ReadAsStreamAsync(readTimeout.Token);
            readTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
            while (endExclusive is null || safePosition < endExclusive.Value)
            {
                ct.ThrowIfCancellationRequested();
                int wanted = endExclusive is long end
                    ? (int)Math.Min(buffer.Length, end - safePosition) : buffer.Length;
                int count;
                readTimeout.CancelAfter(NetworkTimeout);
                try { count = await source.ReadAsync(buffer.AsMemory(0, wanted), readTimeout.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException("No download data received for 30 seconds.");
                }
                finally { readTimeout.CancelAfter(Timeout.InfiniteTimeSpan); }
                if (count == 0) break;
                await file.WriteAsync(buffer.AsMemory(0, count), ct);
                // Only successfully completed writes are eligible for a checkpoint.
                safePosition += count;
                progress.Show(safePosition, received: count);
                if (safePosition - job.DurableBytes >= CheckpointBytes ||
                    clock.Elapsed - lastCheckpoint >= CheckpointInterval)
                {
                    Checkpoint(job, store, file, safePosition);
                    lastCheckpoint = clock.Elapsed;
                }
            }
            if (endExclusive is long expectedEnd && safePosition != expectedEnd)
                throw new IOException($"Connection ended early at byte {safePosition:N0}; expected {expectedEnd:N0}.");

            // For a response without a Content-Length, only a clean EOF sets the size.
            if (job.TotalBytes is null) job.TotalBytes = safePosition;
            Checkpoint(job, store, file, safePosition);
            progress.Show(safePosition, force: true);
            if (safePosition == job.TotalBytes)
            {
                job.ReadyToCommit = true;
                store.Save(job);
                return true;
            }
            return false; // A server may deliver the requested range in smaller pieces.
        }
        finally
        {
            progress.End();
            if (safePosition > job.DurableBytes)
            {
                // Includes graceful Ctrl+C and broken network connections. Do not use
                // the canceled network token to flush already received data.
                try { Checkpoint(job, store, file, safePosition); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    output.Line($"Could not flush the latest data: {ex.Message}. The previous checkpoint will be used.");
                }
            }
        }
    }

    private static bool HasIdentity(DownloadJob job) => job.HubIdentity is not null ||
        job.StrongETag is not null || job.LastModified is not null;

    private static bool SameIdentity(DownloadJob job, string? hubIdentity, string? etag, DateTimeOffset? modified)
    {
        if (job.HubIdentity is not null && hubIdentity is not null)
            return string.Equals(job.HubIdentity, hubIdentity, StringComparison.Ordinal);
        if (job.StrongETag is not null)
            return string.Equals(job.StrongETag, etag, StringComparison.Ordinal);
        if (job.LastModified is not null && modified is not null)
            return job.LastModified.Value == modified.Value;
        return false;
    }

    private static async Task<Reply> SendAsync(DownloadJob job, long offset, CancellationToken ct)
    {
        Uri original = new(job.Url);
        Uri current = original;
        string? hubEtag = null, hubCommit = null;
        string? token = IsHub(original) ? Environment.GetEnvironmentVariable("HF_TOKEN") : null;
        for (int redirects = 0; redirects <= 12; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.UserAgent.ParseAdd("ResilientDownloader/1.0");
            request.Headers.AcceptEncoding.ParseAdd("identity");
            if (IsHub(current) && !string.IsNullOrWhiteSpace(token))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
            if (offset > 0)
            {
                request.Headers.Range = new RangeHeaderValue(offset, null);
                // HF's linked ETag is independent of CDN ETags. Verify the Hub identity
                // separately rather than forwarding it as a CDN If-Range value.
                if (job.HubIdentity is null)
                {
                    if (job.StrongETag is not null && EntityTagHeaderValue.TryParse(job.StrongETag, out var etag))
                        request.Headers.IfRange = new RangeConditionHeaderValue(etag);
                    else if (job.LastModified is DateTimeOffset date)
                        request.Headers.IfRange = new RangeConditionHeaderValue(date);
                }
            }
            using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            headerTimeout.CancelAfter(NetworkTimeout);
            HttpResponseMessage response;
            try { response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerTimeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("Timed out connecting or waiting for response headers.");
            }
            if (IsHub(current))
            {
                hubEtag ??= Header(response, "X-Linked-Etag");
                hubCommit ??= Header(response, "X-Repo-Commit");
            }
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                using (response)
                {
                    var location = response.Headers.Location;
                    if (location is null) throw new StopDownloadException("HTTP redirect has no Location header.");
                    Uri next = location.IsAbsoluteUri ? location : new Uri(current, location);
                    if (!IsHttp(next) || !string.IsNullOrEmpty(next.UserInfo) ||
                        (current.Scheme == "https" && next.Scheme != "https"))
                        throw new StopDownloadException("Refusing an unsafe redirect.");
                    current = next;
                    continue;
                }
            }
            string? identity = hubEtag is not null ? "etag:" + hubEtag :
                hubCommit is not null ? "commit:" + hubCommit : null;
            return new Reply(response, identity);
        }
        throw new StopDownloadException("Too many HTTP redirects.");
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault()?.Trim() : null;

    private static void Checkpoint(DownloadJob job, StateStore store, FileStream file, long safePosition)
    {
        // Order matters: flush payload first, then atomically replace the JSON.
        file.Flush(flushToDisk: true);
        long previous = job.DurableBytes;
        job.DurableBytes = safePosition;
        try { store.Save(job); }
        catch { job.DurableBytes = previous; throw; }
    }

    private static void Reset(DownloadJob job, StateStore store, FileStream file, TransferOutput output)
    {
        // First invalidate the old checkpoint. A crash between this and truncation
        // leaves extra bytes which will be discarded on the next launch.
        job.DurableBytes = 0;
        job.TotalBytes = null;
        job.HubIdentity = null;
        job.StrongETag = null;
        job.LastModified = null;
        job.ReadyToCommit = false;
        store.Save(job);
        output.Saved(job);
        file.SetLength(0);
        file.Position = 0;
        file.Flush(flushToDisk: true);
    }

    private static string Amount(double bytes) => bytes >= 1024L * 1024 * 1024
        ? $"{bytes / 1073741824.0:F2} GiB" : bytes >= 1024 * 1024
        ? $"{bytes / 1048576.0:F2} MiB" : bytes >= 1024 ? $"{bytes / 1024.0:F2} KiB" : $"{bytes:F0} B";
    private static double Percent(double done, double total) => total == 0 ? 100 : Math.Clamp(100.0 * done / total, 0, 100);

    private sealed class ProgressDisplay(long initial, long? total, TransferOutput output)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private long _previous = initial;
        private TimeSpan _last;
        private int _width;
        private double _speed;
        public void Show(long done, int received = 0, bool force = false)
        {
            TimeSpan elapsed = _clock.Elapsed;
            double seconds = (elapsed - _last).TotalSeconds;
            double interval = output.IsParallel && !output.HasLiveRow ? 5 : 1;
            if (!force && seconds < interval)
            {
                // The screen samples the latest byte count even if the next read stalls.
                if (output.HasLiveRow) output.Progress(done, total, _speed, received);
                return;
            }
            if (seconds >= .1)
            {
                double instant = (done - _previous) / seconds;
                _speed = _speed == 0 ? instant : .65 * _speed + .35 * instant;
            }
            _previous = done;
            _last = elapsed;
            if (output.HasLiveRow)
            {
                output.Progress(done, total, _speed, received);
                return;
            }
            string speed = $"{_speed / 1048576:F1} MiB/s";
            string line = total is long size
                ? $"{Percent(done, size),6:F1}% | {Amount(done)} / {Amount(size)} | {speed} | ETA {Eta(size - done, _speed)}"
                : $"{Amount(done)} | {speed}";
            if (!Ui.IsTerminal)
            {
                output.Line(line);
                return;
            }

            int available = Ui.Width - output.PrefixWidth - 1;
            if (total is long known)
            {
                double percent = Percent(done, known);
                string withBar = $"{Ui.Bar(percent)} {line}";
                if (withBar.Length <= available) line = withBar;
                else if (line.Length > available) line = $"{percent:F1}%  {Amount(done)}  {speed}";
            }
            if (output.IsParallel || line.Length > available)
            {
                End();
                output.Line(line, ConsoleColor.Cyan);
            }
            else
            {
                _width = Math.Min(available, Math.Max(_width, line.Length));
                Ui.Write("\r" + line.PadRight(_width), ConsoleColor.Cyan);
            }
        }
        public void End()
        {
            if (_width == 0) return;
            Console.WriteLine();
            _width = 0;
        }
        public static string Eta(double remaining, double speed)
        {
            if (remaining <= 0) return "00:00:00";
            if (speed <= 0) return "--:--:--";
            double seconds = remaining / speed;
            if (seconds > 365 * 86400) return ">1 year";
            var t = TimeSpan.FromSeconds(seconds);
            return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";
        }
    }

    private sealed record Reply(HttpResponseMessage Response, string? HubIdentity);
    private sealed class StopDownloadException(string message) : Exception(message) { }
    private sealed class DownloadBusyException(string target)
        : Exception($"Already active in another session: {target}") { }
    private sealed class RetryDownloadException(string message, TimeSpan? retryAfter) : Exception(message)
    {
        public TimeSpan? RetryAfter { get; } = retryAfter;
    }

    internal sealed class DownloadJob
    {
        public DownloadJob() { }
        public string Id { get; set; } = "";
        public string Url { get; set; } = "";
        public string DirectoryPath { get; set; } = "";
        public string FileName { get; set; } = "";
        public DateTimeOffset CreatedUtc { get; set; }
        public long DurableBytes { get; set; }
        public long? TotalBytes { get; set; }
        public string? StrongETag { get; set; }
        public DateTimeOffset? LastModified { get; set; }
        public string? HubIdentity { get; set; }
        public bool ReadyToCommit { get; set; }
        [JsonIgnore] public string FinalPath => Path.Combine(DirectoryPath, FileName);
        [JsonIgnore] public string PartDirectory => Path.Combine(DirectoryPath, ".download-state");
        [JsonIgnore] public string PartPath => Path.Combine(PartDirectory, Id + ".part");
    }

    private sealed class StateStore(string directory)
    {
        private string StatePath(DownloadJob job) => Path.Combine(directory, job.Id + ".json");

        // Windows paths are case-insensitive in normal use. A stable target
        // key covers both new jobs and older saved jobs with arbitrary IDs.
        private static string TargetKey(string path) => Path.GetFullPath(path).ToUpperInvariant();
        public static bool SameTarget(string first, string second) =>
            string.Equals(TargetKey(first), TargetKey(second), StringComparison.Ordinal);

        public FileStream? TryAcquireTarget(string target)
        {
            string locks = Path.Combine(directory, ".locks");
            Directory.CreateDirectory(locks);
            string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(TargetKey(target))));
            string path = Path.Combine(locks, key + ".lock");
            try
            {
                // File existence is not ownership. Only an open exclusive handle
                // is a lock. Do not delete lock files: deleting/recreating them
                // could let competing processes acquire different handles.
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
            {
                // Windows ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION.
                return null;
            }
        }

        public bool IsActive(DownloadJob job)
        {
            using var lease = TryAcquireTarget(job.FinalPath);
            return lease is null;
        }

        public DownloadJob? Reload(DownloadJob job)
        {
            try { return ReadJob(StatePath(job)); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        public void Save(DownloadJob job)
        {
            string path = StatePath(job);
            string temp = path + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, job, DownloadJsonContext.Default.DownloadJob);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        public void Delete(DownloadJob job) => File.Delete(StatePath(job));
        private static DownloadJob ReadJob(string path)
        {
            // Permit atomic state replacement/deletion while another instance
            // reads a snapshot. The opened handle continues to refer to that
            // complete JSON version even if a newer checkpoint replaces it.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var job = JsonSerializer.Deserialize(stream, DownloadJsonContext.Default.DownloadJob);
            if (job is null || !Guid.TryParseExact(job.Id, "N", out _) ||
                !string.Equals(Path.GetFileNameWithoutExtension(path), job.Id, StringComparison.OrdinalIgnoreCase) ||
                !Uri.TryCreate(job.Url, UriKind.Absolute, out var uri) || !IsHttp(uri) ||
                !string.IsNullOrEmpty(uri.UserInfo) || !Path.IsPathFullyQualified(job.DirectoryPath) ||
                !ValidFileName(job.FileName) || job.DurableBytes < 0 || job.TotalBytes is < 0 ||
                (job.ReadyToCommit && job.TotalBytes != job.DurableBytes))
                throw new JsonException("Invalid download state.");
            return job;
        }

        public List<DownloadJob> Load()
        {
            var jobs = new List<DownloadJob>();
            foreach (string path in Directory.EnumerateFiles(directory, "*.json"))
            {
                try { jobs.Add(ReadJob(path)); }
                // Another session may have completed since enumeration.
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException)
                {
                    Console.Error.WriteLine($"Skipping unreadable state {Path.GetFileName(path)}: {ex.Message}");
                }
            }
            return jobs.OrderBy(j => j.CreatedUtc).ToList();
        }
    }
}

// AOT-safe state persistence; no reflection-based JSON metadata.
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(Program.DownloadJob))]
internal partial class DownloadJsonContext : JsonSerializerContext { }
