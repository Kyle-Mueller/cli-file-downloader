"""Watch three native downloads advance in their original Windows console rows."""
import ctypes
import http.server
import os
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
        self.send_response(200)
        self.send_header("Content-Length", str(2 * len(HALF)))
        self.end_headers()
        for gate in self.server.gates:
            if not gate.wait(timeout=25):
                return
            self.wfile.write(HALF)
            self.wfile.flush()


def wait_for_rows(process, percent):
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
            for y in range(1, len(NAMES) + 1):
                line = ctypes.create_unicode_buffer(80)
                count = ctypes.c_uint32()
                if not console.ReadConsoleOutputCharacterW(handle, line, 79, y << 16, ctypes.byref(count)):
                    raise ctypes.WinError(ctypes.get_last_error())
                rows.append(line[:count.value])
        finally:
            console.CloseHandle(handle)
        if all(row.startswith(f"[{i}] {name} ") and percent in row
               for i, (row, name) in enumerate(zip(rows, NAMES), 1)):
            return
        time.sleep(.1)
    raise AssertionError((percent, rows))


def check():
    with tempfile.TemporaryDirectory() as temp, http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
        dest = Path(temp) / "files"
        env = dict(os.environ, CLI_FILE_DOWNLOADER_STATE_DIR=str(Path(temp) / "state"))
        env.pop("TERM", None)
        server.seeding = True
        server.gates = [threading.Event(), threading.Event()]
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
                    wait_for_rows(process, "0.0%")
                    server.gates[0].set()
                    wait_for_rows(process, "50.0%")
                    server.gates[1].set()
                    assert process.wait(timeout=15) == 0
                finally:
                    for gate in server.gates:
                        gate.set()
                    if process.poll() is None:
                        process.kill()
                        process.wait()
            assert all((dest / name).read_bytes() == HALF * 2 for name in NAMES)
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
