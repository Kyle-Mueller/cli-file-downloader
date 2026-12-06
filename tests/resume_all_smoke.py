"""Check batch scheduling through both the command line and the interactive queue."""
import http.server
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import threading

EXE = Path(sys.argv[1]).resolve()
NAMES = ("first.bin", "second.bin", "third.bin")


class Handler(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        batch = self.server
        name = self.path.removeprefix("/")
        if batch.seeding or name == batch.fail:
            self.send_error(404)
            return

        # A sequential runner must finalize the preceding file before requesting
        # this one. A parallel runner must reach every handler before any reply.
        if batch.parallel:
            try:
                batch.barrier.wait(timeout=15)
            except threading.BrokenBarrierError:
                self.send_error(400, "Transfers did not overlap")
                return
        else:
            index = NAMES.index(name)
            if index and not (batch.dest / NAMES[index - 1]).is_file():
                self.send_error(400, "Preceding file is still unfinished")
                return
        data = name.encode() * 1024
        self.send_response(200)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)


def run(env, *args, input_text="", expected=0):
    result = subprocess.run([str(EXE), *map(str, args)], env=env, input=input_text,
                            capture_output=True, text=True, errors="replace", timeout=40)
    assert result.returncode == expected, (args, result.returncode, result.stdout, result.stderr)
    assert "\x1b" not in result.stdout
    return result.stdout


def check_batch(server, args, keys="", parallel=False, fail=None):
    with tempfile.TemporaryDirectory() as temp:
        server.dest = Path(temp) / "files"
        env = dict(os.environ, CLI_FILE_DOWNLOADER_STATE_DIR=str(Path(temp) / "state"))
        server.seeding = True
        for name in NAMES:
            url = f"http://127.0.0.1:{server.server_port}/{name}"
            run(env, "download", url, server.dest, expected=1)

        before = run(env, "list")
        rows = [row.split("\t") for row in before.splitlines()]
        assert all(len(row) == 4 for row in rows)
        assert [Path(row[3]).name for row in rows] == list(NAMES)
        run(env, "resume", "all", "--other", expected=2)
        run(env, "resume", "all", "--sequential", "--parallel", expected=2)
        run(env, "resume", rows[0][0], "--parallel", expected=2)
        run(env, input_text="A\nB\nQ\n")
        assert run(env, "list") == before

        server.parallel = parallel
        server.fail = fail
        server.barrier = threading.Barrier(len(NAMES) - bool(fail))
        server.seeding = False
        output = run(env, *args, input_text=keys, expected=1 if fail else 0)
        for i, name in enumerate(NAMES, 1):
            path = server.dest / name
            if parallel:
                assert any(line.startswith(f"[{i}] {name} ") for line in output.splitlines()), output
            if name == fail:
                assert not path.exists()
            else:
                assert path.read_bytes() == name.encode() * 1024
        remaining = run(env, "list", "--status").splitlines()
        if fail:
            assert len(remaining) == 1
            row = remaining[0].split("\t")
            assert len(row) == 5 and Path(row[3]).name == fail and row[4] == "paused"
        else:
            assert not remaining


with http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
    server.fail = None
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        check_batch(server, ["resume", "all"])
        check_batch(server, ["resume", "all", "--sequential"])
        check_batch(server, ["resume", "all", "--parallel"], parallel=True)
        check_batch(server, [], keys="A\n\nQ\n")
        check_batch(server, [], keys="A\nP\nQ\n", parallel=True)
        check_batch(server, ["resume", "all", "--parallel"], parallel=True, fail=NAMES[0])
    finally:
        server.shutdown()
        thread.join(timeout=5)
print("Sequential and parallel resume-all smoke test passed.")
