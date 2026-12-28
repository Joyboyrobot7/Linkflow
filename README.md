# Linkflow

**Download one file over several internet connections on Windows.**

This is my first official GitHub project after my fifth semester, when I studied data structures. It started with a question I had about my own PC. If one connection gives me 50 Mbps and another gives me 5 Mbps, why should the second one sit idle while I download a large file?

Splitting the file in half sounds fair until you picture the faster connection finishing its half and waiting for the slower one. That's where the idea of a queue from class came in. Each connection takes a small piece. Whichever one finishes first can go back for more.

![Linkflow showing an active download across two simulated connections](docs/linkflow.png)

*The C# desktop app during a local test. Both connections in this screenshot are simulated.*

## Try it on Windows

Connect two independent sources, such as Wi-Fi and a phone using USB tethering. You can also start with just one. Check the selected adapters before downloading because mobile data may cost money.

| Version | What you get | Run from the repository root |
| --- | --- | --- |
| [Python desktop](python/desktop.py) | Select adapters, choose a destination and check progress | `py -3 python/desktop.py` |
| [Python command line](python/linkflow.py) | List interfaces and choose them by index | `py -3 python/linkflow.py --list` |
| [C# desktop](Linkflow) | Scan Wi-Fi, connect saved networks and see a live speed graph | `dotnet run --project Linkflow/Linkflow.csproj -c Release` |

Use Python 3.11 or newer with Tkinter for the Python desktop version. It uses the standard library and Windows PowerShell. The C# app uses WPF and the .NET 10 SDK. See the [Windows build guide](BUILD.md) and [desktop instructions](Quick-start.txt).

Paste a **direct file link** into either app. For the Python command line, replace the sample address and adapter numbers below with your own. If you omit `--use`, all eligible connections are selected.

```powershell
py -3 python/linkflow.py --list
py -3 python/linkflow.py "https://example.org/file.zip" -o file.zip --use 4 --use 12
```

## How the project took shape

1. **Find the connections.** The first problem was hardware. My built-in Wi-Fi adapter could scan many networks but could only join one at a time. The [Windows network code](Linkflow/Core/Links.cs) finds adapters with an IPv4 gateway and binds each connection to a specific interface.
2. **Give each connection a piece.** The [download engine](Linkflow/Core/Transfer.cs) asks for a single byte to see whether the server supports partial requests. A shared counter tracks the next available byte. Each worker claims a range and writes it at the correct offset, so pieces can arrive in any order.
3. **Handle a connection dropping out.** A first-in, first-out queue holds unfinished ranges. A working connection takes those pieces before starting new ones. A lock prevents two workers from claiming the same piece. The queue only needs space for retries, even for a very large file.
4. **Check the result.** Before combining pieces, the app checks what range came back and whether it belongs to the same version of the file. Both apps can also verify a SHA-256 checksum supplied by the publisher.
5. **Make it usable.** The original C# app shows how much each adapter contributed. I added a [Python version](python/linkflow.py) so the same idea can be explored with a deque, a dictionary and a thread pool.

I used OpenAI Codex to help implement and test both versions. I organized the initial source upload into steps so the commit history is easy to follow.

## What the tests showed

In one 8 MiB local test, the faster simulated link downloaded **5.875 MiB** and the slower one **2.125 MiB**. When one link was deliberately interrupted in a separate run, the other finished the file. The final SHA-256 matched in both cases.

The [local test server](tests/fixture.md) can also return a changed file version, an incorrect byte range or a login page. Run the two suites separately on Windows with Python and the .NET SDK installed.

```powershell
py -3 python/test_linkflow.py
Push-Location tests
dotnet run -c Release
Pop-Location
```

The C# suite passed 15 cases and the Python suite passed 8 tests. Both implementations also downloaded a small HTTPS file over real Wi-Fi. Measuring speed across two independent internet providers is still on my list.

## Limits worth knowing

- Linkflow handles direct HTTP and HTTPS downloads started inside the app. It leaves other applications and Windows routing unchanged. It uses Windows DNS and direct IPv4 connections without your browser cookies or system proxy.
- If a server cannot serve compatible byte ranges, Linkflow can fall back to one connection. The Python version needs a strong ETag for parallel transfers. C# can also use an expected SHA-256 when the server has no strong ETag.
- Two connections to the same router can share one internet speed limit. Server throttling, extra requests and retries also affect the result. A 50 Mbps link plus a 5 Mbps link does not guarantee 55 Mbps.
- Canceling discards the unfinished file. Resuming across app restarts is a feature I'd like to add.
