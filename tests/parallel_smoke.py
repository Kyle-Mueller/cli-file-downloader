"""Exercise shared state and exclusive destination leases across native processes."""
import http.server
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import threading
import time

EXE = Path(sys.argv[1]).resolve()
COUNT = 3
DATA = bytes(range(256)) * 1024
ETAG = '"parallel-v1"'


class Server(http.server.ThreadingHTTPServer):
    request_queue_size = 64
    daemon_threads = True


class Handler(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path not in self.server.expected:
            self.send_error(404)
            return
        # Every worker must reach the server before any transfer may complete.
        with self.server.condition:
            self.server.arrivals[self.path] = self.server.arrivals.get(self.path, 0) + 1
            self.server.condition.notify_all()
        if not self.server.release.wait(timeout=120):
            self.send_error(503)
            return
        try:
            self.send_response(200)
            self.send_header("Content-Length", str(len(DATA)))
            self.send_header("ETag", ETAG)
            self.end_headers()
            self.wfile.write(DATA)
        except OSError:
            # The deliberately killed worker has disconnected.
            pass


def launch(env, *args):
    return subprocess.Popen([str(EXE), *map(str, args)], env=env,
                            stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                            stderr=subprocess.STDOUT, text=True, errors="replace")


def finish(process, expected=0):
    output, _ = process.communicate(timeout=90)
    assert process.returncode == expected, (process.returncode, expected, output)
    return output


def run(env, *args, expected=0):
    result = subprocess.run([str(EXE), *map(str, args)], env=env,
                            stdin=subprocess.DEVNULL, capture_output=True,
                            text=True, errors="replace", timeout=30)
    assert result.returncode == expected, (args, result.returncode, result.stdout, result.stderr)
    return result.stdout


def jobs(env):
    result = {}
    for line in run(env, "list", "--status").splitlines():
        job_id, durable, total, path, status = line.split("\t")
        result[Path(path).name] = (job_id, status)
    return result


with tempfile.TemporaryDirectory() as temp:
    root = Path(temp)
    state = root / "state"
    dest = root / "models"
    env = dict(os.environ, CLI_FILE_DOWNLOADER_STATE_DIR=str(state))
    names = [f"model-{i:02}.gguf" for i in range(COUNT)]
    processes = []
    with Server(("127.0.0.1", 0), Handler) as server:
        server.expected = {"/" + name for name in names}
        server.arrivals = {}
        server.condition = threading.Condition()
        server.release = threading.Event()
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            base = f"http://127.0.0.1:{server.server_port}"
            for name in names:
                processes.append(launch(env, "download", f"{base}/{name}", dest))
            with server.condition:
                assert server.condition.wait_for(
                    lambda: len(server.arrivals) == COUNT, timeout=60
                ), ("not all download sessions reached the server", server.arrivals)

            active = jobs(env)
            assert len(active) == COUNT, active
            assert all(status == "active" for _, status in active.values()), active
            assert len(list(state.glob("*.json"))) == COUNT
            # Both a direct duplicate start and an explicit resume must fail
            # quickly, without creating a second job or network request.
            first = names[0]
            first_id = active[first][0]
            run(env, "download", f"{base}/{first}", dest, expected=3)
            run(env, "resume", first_id, expected=3)
            run(env, "resume", "all")
            run(env, "resume", "all", "--parallel")
            assert server.arrivals["/" + first] == 1
            assert len(list(state.glob("*.json"))) == COUNT

            # Simulate an abrupt process termination, leaving its JSON and part
            # intact. The persistent lock file must not block a replacement.
            victim = processes[0]
            victim.kill()
            victim.communicate(timeout=10)
            after_crash = jobs(env)
            assert after_crash[first] == (first_id, "paused"), after_crash
            assert all(after_crash[name][1] == "active" for name in names[1:])
            processes[0] = launch(env, "resume", first_id)
            with server.condition:
                assert server.condition.wait_for(
                    lambda: server.arrivals.get("/" + first, 0) >= 2, timeout=20
                ), "replacement process could not reacquire the lease"

            server.release.set()
            for process in processes:
                finish(process)
            for name in names:
                assert (dest / name).read_bytes() == DATA, name
            assert not list(state.glob("*.json"))
            assert not list((dest / ".download-state").glob("*.part"))
            assert run(env, "list").strip() == ""
            assert run(env, "list", "--status").strip() == ""
        finally:
            server.release.set()
            for process in processes:
                if process.poll() is None:
                    process.kill()
                process.communicate(timeout=10)
            server.shutdown()
            thread.join(timeout=5)
print(f"Parallel native executable smoke test passed ({COUNT} simultaneous sessions).")
