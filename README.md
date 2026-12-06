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
- Press Ctrl+C during a download to checkpoint and exit. After restarting Windows, reopen the application. Saved jobs are listed automatically: choose a numbered job or `A` to resume all sequentially. There is no automatic Windows startup task.
- Permanent HTTP errors such as 401, 403 and 404 pause the job and return to the menu rather than retry a broken URL endlessly.
- Only one application instance is permitted per Windows user profile. Do not modify partial files or state manually while the application is running.

The downloader verifies range continuity, size, and available remote file identifiers (Hugging Face linked ETag/commit, strong HTTP ETag, or Last-Modified). It does not calculate a cryptographic checksum of the complete downloaded file. Storage durability also depends on the local filesystem or network storage server honoring flush requests.

## Publish a standalone Windows EXE

```powershell
dotnet publish .\cli-file-downloader\cli-file-downloader.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o .\publish
```

Run `publish\cli-file-downloader.exe`. The published executable includes its .NET runtime. The download state is independent of the application's installation directory.

## Verification

The solution and project files are provided as source. A .NET SDK was not available in the environment used to prepare this archive, so a compile and Windows network-disconnect/reboot test have not been performed. Run the build command above before relying on it for large downloads.
