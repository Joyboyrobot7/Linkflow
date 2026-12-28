# Linkflow

[Download for Windows x64](https://github.com/Joyboyrobot7/Linkflow/releases/latest/download/Linkflow-1.0.0-win-x64.zip) · [Browse the C# app](Linkflow) · [Browse the Python version](python) · [Download the source](https://github.com/Joyboyrobot7/Linkflow/archive/refs/heads/main.zip)

Linkflow is my first official GitHub project. I started it after my fifth semester, when I’d just finished studying data structures. I wanted to see if I could use something from class to solve a problem on my own PC.

Say I’m downloading a big file over a 50 Mbps connection and I have another 5 Mbps connection available. Could I put both to work on the same file?

One thing I figured out pretty quickly was that splitting the file in half would leave the faster connection waiting around. So Linkflow hands out small pieces instead. Each time a connection finishes one, it takes another. That way I don’t have to tell the app which connection is faster.

![Linkflow downloading a file across two simulated connections](docs/linkflow.png)

*The Windows app during a local test with two simulated connections.*

## Run the Windows app

1. [Download the Windows ZIP](https://github.com/Joyboyrobot7/Linkflow/releases/latest/download/Linkflow-1.0.0-win-x64.zip), extract it and open **Linkflow.exe**. The .NET runtime is included. This build is unsigned.
2. Choose the connections you want to use. Wi-Fi and a phone connected by USB tethering are one way to try it. Check the switches before starting, especially if you pay for mobile data.
3. Paste a direct HTTP or HTTPS file link, choose a folder and click **Start download**. When it finishes, **Last file** shows how much each connection contributed.

I originally wanted to join two Wi-Fi networks with my laptop’s built-in adapter. It could see several networks, but it could only stay connected to one. If your adapter works like mine, you’ll need another adapter or a different type of connection for the second link.

## Where the queue comes in

The part I found most interesting was what happens when a connection drops halfway through a piece.

The [download engine](Linkflow/Core/Transfer.cs) keeps a counter for the next unclaimed byte. If a connection drops, its unfinished piece goes into a first-in, first-out queue. The next available worker checks that queue before asking for new work. A lock keeps two workers from claiming the same piece.

Each piece has a starting position in the file, so it can go straight to the right place even if the pieces arrive out of order. The app checks the byte ranges and file version before combining them. If the publisher provides a SHA-256 checksum, you can enter it to verify the finished file too.

## Run from source

I started with C# and WPF for the Windows app. It has a Wi-Fi scanner, saved network selection and a live speed graph. The Python version uses a deque, a dictionary and a thread pool, with a choice of desktop or command-line controls.

Run these commands from the repository folder on Windows.

| Version | Requirements | Command |
| --- | --- | --- |
| [C# desktop](Linkflow) | .NET 10 SDK | `dotnet run --project Linkflow/Linkflow.csproj -c Release` |
| [Python desktop](python/desktop.py) | Python 3.11+ with Tkinter | `py -3 python/desktop.py` |
| [Python command line](python/linkflow.py) | Python 3.11+ | `py -3 python/linkflow.py --list` |

The Python command above lists your adapter numbers. Replace the example numbers and URL below with your own. If you leave out `--use`, the app selects all eligible connections.

```powershell
py -3 python/linkflow.py "https://example.org/file.zip" -o file.zip --use 4 --use 12
```

[Build instructions](BUILD.md) · [Windows user guide](Quick-start.txt) · [How the test server works](tests/fixture.md)

## What I tested

In one 8 MiB test, the faster simulated connection handled **5.875 MiB** and the slower one handled **2.125 MiB**. In another test, one connection dropped and the other finished the file. Both files matched the expected checksum.

The 15 C# cases and 8 Python tests passed. Both versions also downloaded a small file over real Wi-Fi. I still want to measure how much time I can save with two separate internet providers.

```powershell
py -3 python/test_linkflow.py
Push-Location tests
dotnet run -c Release
Pop-Location
```

## A few limits

- Linkflow only handles downloads started in the app. It uses direct IPv4 connections without browser cookies or the system proxy.
- Some servers won’t let you download separate parts of a file. In that case, Linkflow can use a single connection.
- Wi-Fi and Ethernet connected to the same router often share a speed limit. Two connections don’t guarantee twice the speed.
- Canceling removes the partial file. I’d like to add a way to resume after closing the app.
