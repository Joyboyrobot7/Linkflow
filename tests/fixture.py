"""Local range-download test server. See fixture.md for the contract."""

from collections import Counter
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import hashlib
import json
import re
import threading
import time
from urllib.parse import urlsplit


FILE = bytes(range(256)) * 32768
SIZE = len(FILE)
UNIQUE = hashlib.shake_256(b"Linkflow fixture").digest(SIZE)
BLOCK = 32 * 1024
ROUTES = {"/range", "/interrupt", "/no-range", "/no-validator",
          "/invalid-range", "/change", "/redirect", "/slow", "/unknown", "/page"}
lock = threading.Lock()
stats = {}


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def handle(self):
        try:
            super().handle()
        except ConnectionResetError:
            # Clients intentionally abandon rejected probes and canceled streams.
            self.close_connection = True

    def log_message(self, *args):
        pass

    def reply(self, status, data=b"", **headers):
        self.send_response(status)
        self.send_header("Content-Length", str(len(data)))
        for name, value in headers.items():
            self.send_header(name, value)
        self.end_headers()
        if data and self.command != "HEAD":
            self.wfile.write(data)

    def do_POST(self):
        self.close_connection = True
        if self.path == "/reset":
            with lock:
                stats.clear()
            self.reply(204, Connection="close")
        elif self.path == "/stop":
            self.reply(204, Connection="close")
            self.server.shutdown()
        else:
            self.reply(404)

    def do_HEAD(self):
        self.do_GET()

    def do_GET(self):
        parts = urlsplit(self.path)
        path = parts.path
        unique = parts.query == "unique=1"
        if path == "/stats":
            with lock:
                data = json.dumps(stats, sort_keys=True).encode()
            self.reply(200, data, **{"Content-Type": "application/json"})
            return
        if path not in ROUTES:
            self.reply(404)
            return
        ip = self.client_address[0]
        with lock:
            row = stats.setdefault(path, {
                "active": 0, "max_active": 0, "max_sources": 0,
                "requests": Counter(), "bytes": Counter(),
                "in_flight": Counter(), "drops": 0, "ranges": Counter(),
            })
            row["requests"][ip] += 1
            row["bytes"][ip] += 0
            if "Range" in self.headers:
                row["ranges"][ip] += 1
            row["active"] += 1
            row["in_flight"][ip] += 1
            row["max_active"] = max(row["max_active"], row["active"])
            row["max_sources"] = max(row["max_sources"], len(row["in_flight"]))
        try:
            if path == "/page":
                self.reply(200, b"<html>Log in</html>", **{"Content-Type": "text/html"})
            elif path == "/redirect":
                self.reply(302, Location="/range?unique=1" if unique else "/range")
            else:
                self.stream(path, ip, row, UNIQUE if unique else FILE)
        except (ConnectionError, TimeoutError):
            self.close_connection = True
        finally:
            with lock:
                row["active"] -= 1
                row["in_flight"][ip] -= 1
                if not row["in_flight"][ip]:
                    del row["in_flight"][ip]

    def stream(self, path, ip, row, payload):
        support = path not in {"/no-range", "/unknown"}
        partial = support and "Range" in self.headers and self.command == "GET"
        first, last = 0, SIZE - 1
        if partial:
            match = re.fullmatch(r"bytes=(\d*)-(\d*)", self.headers["Range"])
            if match and match[1]:
                first = int(match[1])
                if match[2]:
                    last = min(last, int(match[2]))
            elif match and match[2]:
                first = max(0, SIZE - int(match[2]))
            else:
                first = SIZE
            if first > last:
                self.reply(416, **{"Content-Range": f"bytes */{SIZE}"})
                return
        count = last - first + 1
        # Allow a one-byte capability probe, then introduce the chosen fault.
        real_range = partial and count > 1
        drop = real_range and path == "/interrupt" and ip == "127.0.0.2"
        change = real_range and path == "/change"
        invalid = real_range and path == "/invalid-range"
        self.send_response(206 if partial else 200)
        self.send_header("Content-Type", "application/octet-stream")
        self.send_header("Content-Disposition", 'attachment; filename="sample.bin"')
        self.send_header("Accept-Ranges", "bytes" if support else "none")
        if path != "/no-validator":
            self.send_header("ETag", '"v2"' if change else '"v1"')
        if partial:
            start = first + 1 if invalid else first
            self.send_header("Content-Range", f"bytes {start}-{last}/{SIZE}")
        if path != "/unknown":
            self.send_header("Content-Length", str(count))
        if drop or path == "/unknown":
            self.close_connection = True
            self.send_header("Connection", "close")
        self.end_headers()
        if self.command == "HEAD":
            return
        if drop:
            with lock:
                row["drops"] += 1
            count = min(count // 2, 2 * BLOCK)
        end = first + count
        delay = 0.08 if path == "/slow" else (0.008 if ip == "127.0.0.2" else 0.002)
        for pos in range(first, end, BLOCK):
            if count > 1:
                time.sleep(delay)
            data = payload[pos:min(pos + BLOCK, end)]
            if change or invalid:
                data = b"!" * len(data)
            self.wfile.write(data)
            with lock:
                row["bytes"][ip] += len(data)


if __name__ == "__main__":
    with ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
        print(f"http://127.0.0.1:{server.server_port}", flush=True)
        try:
            server.serve_forever(poll_interval=0.1)
        except KeyboardInterrupt:
            pass
