"""Black-box smoke test against a local HTTP server; no external downloads."""
import http.server
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import threading

EXE = Path(sys.argv[1]).resolve()
DATA = bytes(range(256)) * 8192
PREFIX = 1024 * 1024
ETAG = '"smoke-v1"'


class Handler(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        server = self.server
        if self.path != "/model.gguf":
            self.send_error(404)
            return
        offset = self.headers.get("Range")
        if server.phase == "interrupt":
            if not offset:
                self.send_response(200)
                self.send_header("Content-Length", str(len(DATA)))
                self.send_header("ETag", ETAG)
                self.end_headers()
                self.wfile.write(DATA[:PREFIX])
                self.wfile.flush()
                self.close_connection = True
                self.connection.shutdown(socket.SHUT_WR)
            else:
                # Stop the first process with a permanent error, leaving state on disk.
                server.first_resume = offset
                self.send_error(403)
            return

        if offset != f"bytes={PREFIX}-" or self.headers.get("If-Range") != ETAG:
            self.send_error(400, "Expected persisted byte offset and validator")
            return
        server.resumed = True
        self.send_response(206)
        self.send_header("ETag", ETAG)
        self.send_header("Content-Length", str(len(DATA) - PREFIX))
        self.send_header("Content-Range", f"bytes {PREFIX}-{len(DATA)-1}/{len(DATA)}")
        self.end_headers()
        self.wfile.write(DATA[PREFIX:])


def run(env, *args, expected=0):
    result = subprocess.run([str(EXE), *map(str, args)], env=env,
                            stdin=subprocess.DEVNULL, capture_output=True,
                            text=True, errors="replace", timeout=60)
    print(result.stdout, result.stderr)
    assert result.returncode == expected, (args, result.returncode, expected)
    return result.stdout


with tempfile.TemporaryDirectory() as temp:
    root = Path(temp)
    state = root / "state"
    dest = root / "models"
    env = dict(os.environ, CLI_FILE_DOWNLOADER_STATE_DIR=str(state))
    with http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
        server.phase = "interrupt"
        server.first_resume = None
        server.resumed = False
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            url = f"http://127.0.0.1:{server.server_port}/model.gguf"
            assert "download" in run(env, "--help")
            run(env, "download", url, dest, expected=1)
            assert server.first_resume == f"bytes={PREFIX}-"
            assert len(list(state.glob("*.json"))) == 1
            assert not (dest / "model.gguf").exists()
            assert "model.gguf" in run(env, "list")
            server.phase = "resume"
            # A new process must recover the prior job from disk.
            run(env, "resume", "all")
            assert server.resumed
            assert (dest / "model.gguf").read_bytes() == DATA
            assert not list(state.glob("*.json"))
            assert not list((dest / ".download-state").glob("*.part"))
            assert run(env, "list").strip() == ""
            run(env, "download", url, dest, expected=1)
            assert (dest / "model.gguf").read_bytes() == DATA
        finally:
            server.shutdown()
            thread.join(timeout=5)
print("Native executable smoke test passed.")
