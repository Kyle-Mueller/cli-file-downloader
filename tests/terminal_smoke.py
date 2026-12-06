"""Check three per-file bars and their combined progress in a real Windows console."""
import ctypes
import http.server
import os
import re
from pathlib import Path
import subprocess
import sys
import tempfile
import threading
import time

EXE = Path(sys.argv[1]).resolve()
NAMES = ("first.bin", "second.bin", "third.bin")
HALF = b"x" * 65536


class Handler(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        if self.server.seeding:
            self.send_error(404)
            return
        index = NAMES.index(self.path.removeprefix("/"))
        chunk = HALF * (index + 1)
        self.send_response(200)
        self.send_header("Content-Length", str(2 * len(chunk)))
        self.end_headers()
        for gate in (self.server.first_half[index], self.server.finish):
            if not gate.wait(timeout=25):
                return
            self.wfile.write(chunk)
            self.wfile.flush()


def wait_for_rows(process, percentages, overall, *, moving=False):
    console = ctypes.WinDLL("kernel32", use_last_error=True)
    console.CreateFileW.restype = ctypes.c_void_p
    deadline = time.monotonic() + 12
    while time.monotonic() < deadline:
        assert process.poll() is None, "The downloader exited before the transfer completed"
        # CONOUT$ opens the currently active buffer, including the live alternate screen.
        handle = ctypes.c_void_p(console.CreateFileW("CONOUT$", 0x80000000, 3, None, 3, 0, None))
        if handle.value == ctypes.c_void_p(-1).value:
            raise ctypes.WinError(ctypes.get_last_error())
        try:
            rows = []
            for y in range(len(NAMES) + 1):
                line = ctypes.create_unicode_buffer(80)
                count = ctypes.c_uint32()
                if not console.ReadConsoleOutputCharacterW(handle, line, 79, y << 16, ctypes.byref(count)):
                    raise ctypes.WinError(ctypes.get_last_error())
                rows.append(line[:count.value])
        finally:
            console.CloseHandle(handle)
        batch = rows[0]
        file_rows_match = all(row.startswith(f"[{i}] {name} ") and f" {percent}%" in row
                              for i, (row, name, percent) in enumerate(zip(rows[1:], NAMES, percentages), 1))
        rate = re.search(r"([0-9.]+) (?:B|KiB|MiB|GiB)/s", batch)
        has_eta = re.search(r"ETA \d+:\d{2}:\d{2}", batch)
        if (file_rows_match and batch.startswith("Overall [") and f" {overall}%" in batch
                and rate and (not moving or (float(rate[1]) > 0 and has_eta))):
            return
        time.sleep(.1)
    raise AssertionError((overall, percentages, rows))


def check():
    with tempfile.TemporaryDirectory() as temp, http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
        dest = Path(temp) / "files"
        env = dict(os.environ, CLI_FILE_DOWNLOADER_STATE_DIR=str(Path(temp) / "state"))
        env.pop("TERM", None)
        server.seeding = True
        server.first_half = [threading.Event() for _ in NAMES]
        server.finish = threading.Event()
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            for name in NAMES:
                url = f"http://127.0.0.1:{server.server_port}/{name}"
                assert subprocess.run([EXE, "download", url, dest], capture_output=True, env=env, timeout=15).returncode == 1
            server.seeding = False
            with open("CONOUT$", "w") as screen, open("CONIN$", "r") as keyboard:
                process = subprocess.Popen([EXE, "resume", "all", "--parallel"], env=env,
                                           stdin=keyboard, stdout=screen, stderr=screen)
                try:
                    wait_for_rows(process, ["0.0"] * 3, "0.0")
                    # The largest file holds half the batch's bytes.
                    server.first_half[2].set()
                    wait_for_rows(process, ["0.0", "0.0", "50.0"], "25.0", moving=True)
                    for gate in server.first_half:
                        gate.set()
                    wait_for_rows(process, ["50.0"] * 3, "50.0", moving=True)
                    server.finish.set()
                    assert process.wait(timeout=15) == 0
                finally:
                    for gate in [*server.first_half, server.finish]:
                        gate.set()
                    if process.poll() is None:
                        process.kill()
                        process.wait()
            assert all((dest / name).read_bytes() == HALF * (i * 2) for i, name in enumerate(NAMES, 1))
        finally:
            server.shutdown()


if __name__ == "__main__":
    if sys.argv[2:] == ["--console"]:
        check()
    else:
        # The CI runner redirects its own output. Use a real console for the downloader.
        subprocess.run([sys.executable, __file__, str(EXE), "--console"],
                       creationflags=subprocess.CREATE_NEW_CONSOLE, check=True, timeout=75,
                       stdout=sys.stdout, stderr=sys.stderr)
        print("Live per-file progress bars passed.")
