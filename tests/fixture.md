# Local download fixture

Run `py -3 fixture.py` from this directory with Python 3.9 or newer. The first line on standard output is the base URL. The server uses a free TCP port on `127.0.0.1` and stops on Ctrl+C or `POST /stop`. No dependencies or network changes are needed.

Bind two clients to `127.0.0.2` and `127.0.0.3`. The server inserts an 8 ms delay per 32 KiB block for the first source and 2 ms for the second. This tests source binding, scheduling and recovery on loopback. It cannot measure bandwidth across independent internet providers.

## Expected files

All successful complete payloads are 8,388,608 bytes. Use the second variant for file assembly checks because its blocks are distinguishable.

| Variant | SHA-256 |
| --- | --- |
| Default, byte values 0 through 255 repeated 32,768 times | `7d212b9c884f5c77896de960ae17cc341cda43b14d6a971f34ca29ebd4badf7f` |
| Add `?unique=1` to a file URL for deterministic nonrepeating bytes | `f9834d8f45376e9bc7061f823c525fc05db80d626feae87f62d898750cb5031f` |

## GET and HEAD endpoints

Each regular file has the strong ETag `"v1"` unless specified below. HEAD requests always describe the full file. Responses to single-byte probes such as `Range: bytes=0-0` are valid even on the fault endpoints. Faults apply to ranges longer than one byte.

| Path | Behavior |
| --- | --- |
| `/range` | Serves HTTP 206 for a single valid byte range, 416 for an unsatisfiable range, and 200 for a full GET. |
| `/interrupt` | For source `127.0.0.2`, closes the response early after sending half the range or 64 KiB, whichever is smaller. Other sources work normally. |
| `/no-range` | Ignores Range and serves HTTP 200 with a known length. |
| `/no-validator` | Serves ranges without ETag or Last-Modified. |
| `/invalid-range` | Reports an incorrect range start and sends corrupted bytes. |
| `/change` | Returns corrupted partial data with ETag `"v2"`, even if the client sent a condition. |
| `/redirect` | Sends a relative 302 redirect to `/range`, preserving `?unique=1` when present. |
| `/slow` | Delays 80 ms per block for cancellation tests. |
| `/unknown` | Ignores Range and ends a full HTTP 200 response by closing the connection without Content-Length. |

The two corrupted endpoints allow a clean full GET. A client may reject the transfer or safely restart with a single stream. Check the digest before accepting success.

## Observations

`GET /stats` returns JSON keyed by path without the query string. `POST /reset` starts a fresh set of counters. Omit the body on POST requests. Each path includes the following fields.

| Key | Meaning |
| --- | --- |
| `active`, `max_active` | Current and peak simultaneous requests. |
| `max_sources` | Peak number of distinct source addresses serving requests at the same time. |
| `requests`, `ranges`, `in_flight` | Request counts, Range header counts and active request counts keyed by source IP. |
| `bytes` | Body bytes written to sockets per source, including probes, retries and discarded data. |
| `drops` | Number of deliberately truncated responses. |

For a two-source test, check that `max_sources` reached 2 and that both sources sent more than probe bytes. On `/interrupt`, also check that `drops` is positive. Verify the final file separately because the OS can buffer writes after the client has abandoned a request.
`/page` returns an HTML page without an attachment header for the sign-in page test.
