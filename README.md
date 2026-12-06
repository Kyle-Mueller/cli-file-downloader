# cli-file-downloader

A Windows console application for large, resumable HTTP(S) downloads, including Hugging Face GGUF and Strata models. Targets .NET 11 (`net11.0-windows`) with no third-party NuGet dependencies.

## Getting started

Install the .NET 11 SDK and a Visual Studio version that supports .NET 11 and `.slnx` solutions. Open `cli-file-downloader.slnx`, select `cli-file-downloader`, and press Ctrl+F5.

Alternatively, from the repository root in PowerShell:

```powershell
dotnet build .\cli-file-downloader.slnx
dotnet run --project .\cli-file-downloader\cli-file-downloader.csproj
```

## Download a model

Choose `N` to create a new download and enter the URL and destination **directory**:

```text
File URL: https://huggingface.co/strata-engine/Hy4-Flash-Strata/blob/main/Hy4-Flash-SQ-64.strata
Destination folder: Z:\AI\GPT\models\strata-engine.Hy4-Flash-Strata
```

Hugging Face `/blob/` URLs are converted to `/resolve/` URLs automatically. The filename is inferred from the URL. The application creates the destination directory if needed and never overwrites an existing final file.

For gated/private Hugging Face files, set `HF_TOKEN` in your environment before starting the application. It is sent only to the HTTPS Hugging Face origin and is never stored in the download state. Use a read-only token. Do not put credentials in download URLs: URLs are stored locally in plain JSON.

## Recovery and persistence

- Each job is saved in `%LOCALAPPDATA%\ResilientDownloader\.download-state\<job-id>.json` before the destination is opened. This remains accessible even when a mapped drive is offline.
- The payload is streamed into `<destination>\.download-state\<job-id>.part`. There is no extra full copy of the file. On successful completion it is renamed into the destination folder.
- A checkpoint flushes the payload to disk before replacing its state JSON, every 32 MiB or five seconds of active transfer. A graceful shutdown attempts to flush any remaining received data. After a crash, an uncommitted tail is discarded; at most the bytes since the last successful checkpoint need to be fetched again if the disk retains the saved prefix.
- Temporary HTTP, network and local I/O failures retry indefinitely with exponential backoff (2 to 60 seconds under normal conditions, or the server's Retry-After value where applicable). Connections and network reads have timeouts. A mapped network drive may take additional time to return control to the application because Windows manages SMB I/O.
- On retry, the original URL is requested again so expired signed CDN links can be refreshed. HTTP Range, Content-Range, total size and available remote validators are checked before appending. A server that ignores Range requests, changes the file, or supplies no usable validator may force a restart from zero rather than combine different file versions.
- Press Ctrl+C during a download to checkpoint and exit. After restarting Windows, reopen the application. Saved jobs are listed automatically: choose a numbered job, or press `A` to resume all. At the mode prompt, press Enter or `S` for one at a time, `P` for all at once, or `B` to go back. There is no automatic Windows startup task.
- Permanent HTTP errors such as 401, 403 and 404 pause the job and return to the menu rather than retry a broken URL endlessly.
- You can open as many downloader instances as your system can run. Each can download a different file using the same saved job directory. The interactive list marks jobs as active or paused. Selecting an active job skips it instead of closing the application or opening a duplicate transfer.
- Each destination path has its own exclusive file-handle lease under the local state directory's `.locks` folder. The lease is held across network retries and finalization. The OS releases it on process exit, crash or reboot; the small empty lock files are deliberately retained. Their existence does not mean a job is running.
- Both resume modes skip jobs owned by another session. Sequential mode processes jobs in creation order. Parallel mode starts all idle jobs in the current process, so a paused or retrying transfer lets the others continue. Ctrl+C checkpoints all running transfers before exit.
- Stop older single-instance versions before upgrading. Do not modify partial files, state, or lock files manually while any session is running. Use the same state directory and consistent absolute paths for a destination; different state directories, Windows user profiles, PCs, drive-letter aliases, junctions or other aliases to the same physical file are not coordinated.

The downloader verifies range continuity, size, and available remote file identifiers (Hugging Face linked ETag/commit, strong HTTP ETag, or Last-Modified). It does not calculate a cryptographic checksum of the complete downloaded file. Storage durability also depends on the local filesystem or network storage server honoring flush requests.

## Command-line usage

Running the executable without arguments opens a numbered queue with transfer status, saved progress and destination paths. In a terminal, progress bars show how much of a known-size file has arrived. Resume all gives each file a progress bar that updates in place, in both sequential and parallel mode. The **Overall** bar stays above every page. It counts saved and newly downloaded bytes across the batch and shows the combined transfer speed. The ETA appears once all included file sizes are known and data is flowing. Jobs owned by another session are skipped. When the queue exceeds the terminal height, the display cycles through pages. Redirected output uses plain text. Set `NO_COLOR=1` to turn off color. For other applications or scripts, use:

```powershell
.\cli-file-downloader.exe download "https://huggingface.co/strata-engine/Hy4-Flash-Strata/blob/main/Hy4-Flash-SQ-64.strata" "Z:\AI\GPT\models\strata-engine.Hy4-Flash-Strata"
.\cli-file-downloader.exe list
.\cli-file-downloader.exe list --status
.\cli-file-downloader.exe resume all                 # Sequential by default
.\cli-file-downloader.exe resume all --sequential
.\cli-file-downloader.exe resume all --parallel
.\cli-file-downloader.exe resume <job-id>
.\cli-file-downloader.exe --help
```

`download` resumes an existing saved job when its URL and destination match. `list` returns tab-separated job ID, durable bytes, total bytes (or a dash) and destination path. The optional `list --status` appends a fifth tab-separated field (`active` or `paused`); status is a point-in-time observation. Exit codes: 0 success, 1 failed or paused, 2 invalid command/arguments, 3 destination already active in another session, 130 interrupted. `resume all` skips active jobs without treating them as failures. Set `CLI_FILE_DOWNLOADER_STATE_DIR` to an absolute directory to isolate job state when necessary. Keep all sessions targeting the same files on the same state directory.

### Start multiple downloads

For saved jobs, run `resume all --parallel` in one process. To start new downloads independently, open a window for each file from PowerShell:

```powershell
Start-Process -FilePath .\cli-file-downloader.exe
Start-Process -FilePath .\cli-file-downloader.exe
```

Each window can independently start or resume a download. For scripted launches, call `download <url> <directory>` with the appropriate arguments in separate processes. All sessions share saved progress; transfers compete for the available network and disk bandwidth.

## Publish a standalone Windows native EXE

Install the .NET 11 SDK and the Visual Studio Desktop development with C++ workload on a Windows x64 build machine.

```powershell
dotnet publish .\cli-file-downloader\cli-file-downloader.csproj -c Release -r win-x64 --self-contained true -o .\publish
```

Native AOT compiles the app and required runtime code into `publish\cli-file-downloader.exe`. Users do not need a separate .NET installation. The executable is unsigned. The state directory is independent of the application's installation directory.

## Development and releases

- Work on `development`; open a pull request from `development` into `main`.
- The **CI and draft release** workflow runs on development pushes, pull requests targeting main, and pushes to main. The **Build Windows x64 AOT** job publishes a native executable, runs a local HTTP test of interrupted downloads and cross-process resume, and uploads the executable and SHA-256 checksum as a workflow artifact.
- A successful push to `main` (normally a merged PR) also creates an unpublished GitHub draft release with the exact built commit as its target, generated release notes, `cli-file-downloader.exe`, and `SHA256SUMS.txt`.
- Versions use `v0.1.<workflow run number>`. Numbers can have gaps because development and PR builds also consume run numbers. The executable's version is derived from the same number.
- Open the repository's Releases page, inspect the draft, review/edit the release notes, check that both assets are present, and click **Publish release** yourself. The workflow never publishes a release automatically and does not overwrite existing release notes or assets.
- To retry a failed workflow, use Actions > the failed run > Re-run jobs. If an interrupted release upload left an incomplete draft, inspect and delete that draft before rerunning. Do not delete published releases to retry.
- To enforce the branch policy, a repository administrator should create a ruleset for `main` requiring pull requests and the **Build Windows x64 AOT** status check, and disallow direct pushes, force pushes, and branch deletion. Do not require self-approval if you are the sole maintainer; instead use the required CI check. Configure the rule after the first check has appeared in GitHub.
- Keep GitHub Actions enabled, including the first-party actions used by the workflow. The release job requests a repository-scoped `GITHUB_TOKEN` with contents write permission; no personal access token is needed.

## Verification

The Windows CI smoke test uses only a local HTTP server and verifies the published executable, durable download state, HTTP range resume in a second process, exact final bytes, and refusal to overwrite an existing file. The parallel smoke test additionally holds three independent download sessions open at the same time, verifies active status and duplicate rejection, kills one process and resumes its job in another process, and checks the final bytes and state cleanup. A Windows console test watches three files advance in their original screen rows and checks their byte-weighted overall progress, speed and ETA. The batch smoke test exercises both resume modes through the CLI and menu, verifies overlapping requests in parallel mode and ordered completion in sequential mode, and checks that other jobs finish when one pauses. These tests are not full physical reboot, disk-power-loss, SMB, or Starlink tests.
