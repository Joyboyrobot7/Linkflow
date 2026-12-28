"""Download one file over several Windows network interfaces. Python 3.11+."""
from __future__ import annotations

import argparse
from collections import deque
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
from dataclasses import dataclass
import hashlib
import http.client as http
import json
import os
from pathlib import Path
import re
import socket
import struct
import subprocess
import tempfile
from threading import Event, Lock
from urllib.parse import urljoin, urlsplit


@dataclass(frozen=True)
class Link:
    name: str
    index: int
    ip: str


def adapters() -> list[Link]:
    """Ask Windows for connected adapters with an IPv4 gateway."""
    script = r"""
    $ErrorActionPreference = 'Stop'
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
    $rows = Get-NetIPConfiguration | Where-Object {
        $_.NetAdapter.Status -eq 'Up' -and $_.IPv4DefaultGateway -and $_.IPv4Address
    } | ForEach-Object {
        [pscustomobject]@{
            name=$_.InterfaceAlias
            index=$_.InterfaceIndex
            ip=$_.IPv4Address[0].IPAddress
        }
    }
    ConvertTo-Json -InputObject @($rows) -Compress
    """
    result = subprocess.run(
        ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", script],
        capture_output=True, check=True, encoding="utf-8-sig", timeout=30,
        creationflags=subprocess.CREATE_NO_WINDOW,
    )
    return [Link(**item) for item in json.loads(result.stdout)]


class NetworkError(Exception):
    """Only failures of the remote transfer can be retried on another link."""


class Cancelled(Exception):
    pass


def dial(link: Link):
    def connect(address, timeout, source_address=None):
        host, port = address
        last_error = None
        for _, _, _, _, addr in socket.getaddrinfo(host, port, socket.AF_INET, socket.SOCK_STREAM):
            sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            try:
                sock.settimeout(timeout)
                # Winsock IP_UNICAST_IF takes a network-order interface index.
                sock.setsockopt(socket.IPPROTO_IP, 31, struct.pack("!I", link.index))
                sock.bind((link.ip, 0))
                sock.connect(addr)
                return sock
            except OSError as exc:
                last_error = exc
                sock.close()
        raise last_error or OSError("No IPv4 route")
    return connect


@contextmanager
def request(link, url, start=None, end=None, tag=None):
    headers = {"Accept-Encoding": "identity", "User-Agent": "Linkflow-Python/1.0",
               "Connection": "close"}
    if start is not None:
        headers["Range"] = f"bytes={start}-{end}"
    if tag:
        headers["If-Range"] = tag
    for _ in range(9):
        parts = urlsplit(url)
        if parts.scheme not in ("http", "https") or not parts.hostname or parts.username is not None:
            raise ValueError("Use a direct HTTP(S) URL without credentials.")
        client = http.HTTPSConnection if parts.scheme == "https" else http.HTTPConnection
        conn = client(parts.hostname, parts.port, timeout=15)
        # Retain Python's hostname checks, TLS verification and SNI.
        conn._create_connection = dial(link)
        response = None
        try:
            try:
                path = (parts.path or "/") + ("?" + parts.query if parts.query else "")
                conn.request("GET", path, headers=headers)
                response = conn.getresponse()
            except (OSError, http.HTTPException) as exc:
                raise NetworkError(str(exc)) from exc
            if response.status in (301, 302, 303, 307, 308):
                location = response.getheader("Location")
                if not location:
                    raise NetworkError("Missing redirect address")
                url = urljoin(url, location)
                if parts.scheme == "https" and urlsplit(url).scheme != "https":
                    raise NetworkError("Refusing a redirect from HTTPS to HTTP")
                continue
            if response.getheader("Content-Encoding", "identity").lower() != "identity":
                raise NetworkError("Server ignored the identity encoding request")
            if response.headers.get_content_type() in ("text/html", "application/xhtml+xml"):
                if response.headers.get_content_disposition() != "attachment":
                    raise NetworkError("Received a web page. Copy a direct file link.")
            yield response, url
            return
        finally:
            if response is not None:
                response.close()
            conn.close()
    raise NetworkError("Too many redirects")


def body(response, limit, stop):
    data = bytearray()
    while len(data) < limit:
        if stop.is_set():
            raise Cancelled
        try:
            block = response.read(min(65536, limit - len(data)))
        except (OSError, http.HTTPException) as exc:
            raise NetworkError(str(exc)) from exc
        if not block:
            break
        data.extend(block)
    return data


def download(url, output, links, checksum="", progress=None, stop=None):
    """Save a verified file without replacing an existing path. Return bytes per link.

    The optional progress function receives (mode, copied, total, per_link).
    It may run on a worker thread. Pass a threading.Event to cancel.
    """
    output = Path(output).absolute()
    if output.exists():
        raise FileExistsError("Choose a new output name.")
    if os.name != "nt":
        raise RuntimeError("This version requires Windows.")
    if ":" in output.name or (hasattr(os.path, "isreserved") and os.path.isreserved(output.name)):
        raise ValueError("Invalid destination file name")
    if checksum and not re.fullmatch("[0-9a-fA-F]{64}", checksum):
        raise ValueError("Expected 64 hexadecimal characters for SHA-256.")
    links = list(dict.fromkeys(links))
    if not links:
        raise ValueError("Select an adapter with an IPv4 gateway.")
    stop = stop or Event()
    counts = dict.fromkeys(links, 0)
    lock = Lock()

    def report(mode, total):
        if progress:
            progress(mode, sum(counts.values()), total, counts.copy())

    def whole(file, response, link):
        if response.status != 200:
            raise NetworkError(f"Server returned HTTP {response.status}")
        total = response.length
        file.seek(0)
        file.truncate()
        counts.update(dict.fromkeys(links, 0))
        while block := body(response, 65536, stop):
            file.write(block)
            counts[link] += len(block)
            report("Single connection", total)
        if total is not None and counts[link] != total:
            raise NetworkError("Incomplete file")

    def parallel(file, target, tag, total):
        # Keep only the next unclaimed offset and a FIFO of interrupted ranges.
        # A slow worker can fail after all the other workers have gone idle.
        retry = deque()
        cursor = 0
        size = min(512 * 1024, max(1, total // len(links)))

        def worker(link):
            nonlocal cursor
            while True:
                if stop.is_set():
                    raise Cancelled
                with lock:
                    if retry:
                        start, end = retry.popleft()
                    elif cursor < total:
                        start, end = cursor, min(cursor + size, total) - 1
                        cursor = end + 1
                    else:
                        return link
                try:
                    with request(link, target, start, end, tag) as (resp, final):
                        expected = f"bytes {start}-{end}/{total}"
                        if (resp.status != 206 or final != target or
                                resp.getheader("Content-Range") != expected or
                                resp.getheader("ETag") != tag):
                            raise NetworkError("Range or version mismatch")
                        piece = body(resp, end - start + 2, stop)
                        if len(piece) != end - start + 1:
                            raise NetworkError("Short or oversized piece")
                except NetworkError:
                    with lock:
                        retry.append((start, end))
                    return None
                with lock:
                    file.seek(start)
                    file.write(piece)
                    counts[link] += len(piece)
                    report("Parallel download", total)

        available = links
        with ThreadPoolExecutor(max_workers=len(links)) as pool:
            while available and (cursor < total or retry):
                available = list(filter(None, pool.map(worker, available)))
        return not retry and cursor == total and sum(counts.values()) == total

    def fetch(file):
        if len(links) > 1:
            for link in links:
                if stop.is_set():
                    raise Cancelled
                try:
                    with request(link, url, 0, 0) as (probe, target):
                        if probe.status == 200:
                            whole(file, probe, link)
                            return
                        span = re.fullmatch(r"bytes 0-0/(\d+)", probe.getheader("Content-Range", ""))
                        tag = probe.getheader("ETag", "")
                        if (probe.status != 206 or not span or int(span[1]) < 2
                                or not re.fullmatch(r'"[^"]*"', tag)):
                            break
                    if parallel(file, target, tag, int(span[1])):
                        return
                    break
                except NetworkError:
                    continue
        for link in links:
            if stop.is_set():
                raise Cancelled
            try:
                with request(link, url) as (response, _):
                    whole(file, response, link)
                    return
            except NetworkError as error:
                last = error
        raise last

    with tempfile.NamedTemporaryFile(dir=output.parent, suffix=".part", delete=False) as tmp:
        partial = Path(tmp.name)
    try:
        with partial.open("w+b") as file:
            fetch(file)
            file.flush()
            if file.seek(0, os.SEEK_END) != sum(counts.values()):
                raise ValueError("File size mismatch.")
            if checksum:
                file.seek(0)
                if hashlib.file_digest(file, "sha256").hexdigest() != checksum.lower():
                    raise ValueError("SHA-256 mismatch. File discarded.")
        if stop.is_set():
            raise Cancelled
        try:
            Path(str(partial) + ":Zone.Identifier").write_bytes(b"[ZoneTransfer]\r\nZoneId=3\r\n")
        except OSError:
            pass  # Some destination file systems have no alternate streams.
        partial.rename(output)  # Windows refuses an existing destination.
        return counts
    finally:
        partial.unlink(missing_ok=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("url", nargs="?")
    parser.add_argument("-o", "--output", type=Path)
    parser.add_argument("--list", action="store_true", help="show connected IPv4 interfaces")
    parser.add_argument("--use", type=int, action="append", help="adapter index, repeat to combine")
    parser.add_argument("--sha256", default="")
    args = parser.parse_args()
    links = adapters()
    if args.list:
        for link in links:
            print(link.index, link.name, link.ip)
        return
    if not args.url or not args.output:
        parser.error("Provide a URL and -o FILE, or use --list.")
    if args.use:
        links = [link for link in links if link.index in args.use]
        if {link.index for link in links} != set(args.use):
            parser.error("An adapter is unavailable. Run --list again.")

    def update(mode, done, total, counts):
        print(f"\r{mode}   {done:,} / {total or '?'} bytes   ", end="", flush=True)

    try:
        result = download(args.url, args.output, links, args.sha256, update)
    except (NetworkError, ValueError, OSError) as exc:
        parser.exit(1, f"\nDownload failed. {exc}\n")
    print("\nSaved", args.output)
    for link, count in result.items():
        print(f"{link.name}   {count:,} bytes")


if __name__ == "__main__":
    main()
