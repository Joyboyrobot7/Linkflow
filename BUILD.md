# Linkflow for Windows

This directory contains the C# WPF application and download engine tests. The standalone executable includes the .NET Windows Desktop runtime. The project uses the .NET 10 SDK with no third-party NuGet dependencies.

## Build from the extracted directory

Use PowerShell on Windows x64 with the .NET 10 SDK. NuGet access is needed for any missing runtime packs.

```powershell
dotnet publish .\Linkflow\Linkflow.csproj -c Release -o .\publish
```

Open `publish\Linkflow.exe`. The first launch may extract native libraries to the standard .NET temporary bundle directory.

## Reproduce the tests

Install Python 3 with the Windows py launcher. The fixture listens only on loopback. The client binds separate sockets to three loopback addresses using the same interface selection code as the real application.

```powershell
Set-Location .\tests
dotnet run -c Release
```

The runner starts and stops the local server. Each accepted file is checked against the known digest of an 8 MiB nonrepeating payload. The harness also verifies collision handling, partial file cleanup and the Windows Internet zone. Use an NTFS workspace. For a small live smoke test on the first available adapter, run the following from the tests folder.

```powershell
dotnet run -c Release -- https://www.microsoft.com/robots.txt
```

## What was checked on the development PC

* The local suite passed 15 cases, including concurrent transfers on two and three source addresses, loss of one source, redirects, servers without range or version support, a bad Content-Range, a changing ETag, unknown length, cancellation, checksum failure, an HTTP error, a single link, trusted checksum mode, and a web page instead of a file.
* A WPF integration run completed a simulated two-source download with a matching SHA-256. Native scans listed nearby networks and the current connection. A small HTTPS download succeeded over the real Wi-Fi adapter. The packaged executable opened and responded.
* Only one internet-facing connection was active. Actual combined bandwidth over different providers and switching to another live Wi-Fi network were not tested.

## Source map

* `Linkflow/Core/Links.cs` discovers eligible adapters and binds each HTTP client's sockets to a Windows interface index and source IP.
* `Linkflow/Core/Transfer.cs` handles probing, partitioning, range checks, retries, checksum verification and file publication.
* `Linkflow/WifiService.cs` calls Windows WLAN APIs using saved profiles.
* `MainWindow` and `Networks` contain the desktop interface.
* `tests/fixture.md` describes the offline test server.
