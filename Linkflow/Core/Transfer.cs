using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Linkflow;

public sealed class Channel(Link link) : IDisposable
{
    public readonly Link Link = link;
    internal readonly HttpClient Client = link.OpenClient();
    public long Received;
    public long Saved;
    public volatile string State = "Ready";
    public void Dispose() => Client.Dispose();
}

public sealed class Transfer : IDisposable
{
    public readonly Channel[] Channels;
    public volatile string Phase = "Contacting server";
    public volatile string Detail = "";
    public long Length = -1;
    public long Done => Channels.Sum(x => Interlocked.Read(ref x.Saved));
    public bool UsedRanges { get; private set; }
    public bool ZoneMarked { get; private set; }
    public string? Digest { get; private set; }
    private readonly Uri source;
    public string Host => source.IdnHost;
    private readonly string folder;
    private readonly string? fileName;
    private readonly string? expectedHash;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(18);

    public static bool IsWeb(Uri uri) => uri.IsAbsoluteUri && (uri.Scheme == "http" || uri.Scheme == "https")
        && uri.Host.Length > 0 && uri.UserInfo.Length == 0;

    public Transfer(Uri url, string directory, string? requestedName, IEnumerable<Link> links, string? sha256 = null)
    {
        if (!IsWeb(url)) throw new ArgumentException("Use a direct HTTP or HTTPS file link without embedded credentials.");
        source = url;
        folder = Path.GetFullPath(directory);
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("Choose an existing destination folder.");
        if (!string.IsNullOrWhiteSpace(requestedName))
        {
            fileName = SafeName(requestedName);
            if (fileName != requestedName) throw new ArgumentException("Use a simple file name with no path, reserved characters or trailing spaces.");
        }
        if (!string.IsNullOrWhiteSpace(sha256))
        {
            expectedHash = sha256.Trim();
            if (!Regex.IsMatch(expectedHash, @"\A[0-9a-fA-F]{64}\z"))
                throw new ArgumentException("A SHA-256 checksum must contain 64 hexadecimal characters.");
        }
        Channels = links.Where(l => l.Ready).DistinctBy(l => l.Id).Select(x => new Channel(x)).ToArray();
        if (Channels.Length == 0) throw new ArgumentException("Select a connected network adapter.");
    }

    static string SafeName(string raw)
    {
        string name = new(raw.Select(c => Path.GetInvalidFileNameChars().Contains(c) ||
            char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? '_' : c).ToArray());
        name = name.Trim().Trim('.').Trim();
        if (name.Length == 0 || name.Length > 200) return "download.bin";
        if (Regex.IsMatch(name, @"^(con|aux|prn|nul|conin\$|conout\$|(com|lpt)[0-9¹²³])\s*(\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            name = "_" + name;
        return name;
    }

    void CheckPage(HttpResponseMessage response)
    {
        var h = response.Content.Headers;
        if ((h.ContentType?.MediaType is "text/html" or "application/xhtml+xml") &&
            !string.Equals(h.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase) &&
            !(fileName?.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ?? false))
            throw new InvalidDataException("The site returned a web page. Copy a direct file link, or enter a .html name to save this page.");
    }

    static string SuggestedName(HttpResponseMessage response)
    {
        var disposition = response.Content.Headers.ContentDisposition;
        var suggestion = (disposition?.FileNameStar ?? disposition?.FileName)?.Trim('"');
        if (string.IsNullOrWhiteSpace(suggestion))
            suggestion = Uri.UnescapeDataString(response.RequestMessage!.RequestUri!.AbsolutePath.Split('/').Last());
        string name = SafeName(suggestion);
        if (response.Content.Headers.ContentType?.MediaType == "text/html" && !name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            name = "download.html";
        return name;
    }

    public async Task<string> RunAsync(CancellationToken ct)
    {
        string part = Path.Combine(folder, $".linkflow-{Guid.NewGuid():N}.part");
        bool created = false;
        try
        {
            string name;
            using (var file = File.OpenHandle(part, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.Asynchronous | FileOptions.RandomAccess))
            {
                created = true;
                name = await Download(file, ct);
                ct.ThrowIfCancellationRequested();
                if ((Length >= 0 && Done != Length) || RandomAccess.GetLength(file) != Done)
                    throw new IOException("The file size did not match. Try a fresh link.");
                RandomAccess.FlushToDisk(file);
            }
            if (expectedHash != null)
            {
                Phase = "Verifying SHA-256";
                await using var input = File.OpenRead(part);
                Digest = Convert.ToHexString(await SHA256.HashDataAsync(input, ct));
                if (!Digest.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("SHA-256 mismatch. The file was discarded.");
            }
            // Mark downloads as Internet files on file systems that support zone information.
            try
            {
                await File.WriteAllTextAsync(part + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", ct);
                ZoneMarked = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { }
            ct.ThrowIfCancellationRequested();
            string final = fileName ?? name;
            for (int i = 0; ; i++)
            {
                var dest = Path.Combine(folder, i == 0 ? final : $"{Path.GetFileNameWithoutExtension(final)} ({i}){Path.GetExtension(final)}");
                try { File.Move(part, dest, false); }
                catch (IOException) when (i < 10000 && (File.Exists(dest) || Directory.Exists(dest))) { continue; }
                created = false;
                Phase = "Complete";
                return dest;
            }
        }
        finally
        {
            if (created) File.Delete(part);
        }
    }

    static async Task<HttpResponseMessage> Send(Channel channel, Uri url, CancellationToken ct,
        long? start = null, long? end = null, EntityTagHeaderValue? tag = null)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(Deadline);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (start.HasValue) request.Headers.Range = new RangeHeaderValue(start, end);
        if (tag != null) request.Headers.IfRange = new RangeConditionHeaderValue(tag);
        var response = await channel.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timer.Token);
        if (response.Content.Headers.ContentEncoding.Any(x => !x.Equals("identity", StringComparison.OrdinalIgnoreCase)))
        {
            response.Dispose();
            throw new HttpRequestException("The server ignored the request for an uncompressed file.");
        }
        return response;
    }

    static bool IsChunk(HttpResponseMessage response, long offset, long size, long total)
    {
        var h = response.Content.Headers;
        var range = h.ContentRange;
        return response.StatusCode == HttpStatusCode.PartialContent &&
            range != null && range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) &&
            range.From == offset && range.To == offset + size - 1 && range.Length == total &&
            (h.ContentLength == null || h.ContentLength == size);
    }

    // Distinguish a failed network read (safe to retry) from a filesystem failure.
    static async Task Copy(HttpResponseMessage response, Channel channel, SafeFileHandle file,
        long offset, long size, CancellationToken ct)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        long saved = 0;
        try
        {
            while (true)
            {
                int n;
                try
                {
                    timer.CancelAfter(Deadline);
                    n = await stream.ReadAsync(buffer.AsMemory(), timer.Token);
                    timer.CancelAfter(Timeout.Infinite);
                }
                catch (IOException e) { throw new HttpRequestException("The server interrupted the transfer.", e); }
                if (n == 0) break;
                Interlocked.Add(ref channel.Received, n);
                if (size >= 0 && n > size - saved) throw new HttpRequestException("The response exceeded the expected size.");
                await RandomAccess.WriteAsync(file, buffer.AsMemory(0, n), offset + saved, ct);
                saved += n;
                Interlocked.Add(ref channel.Saved, n);
            }
            if (size >= 0 && size != saved) throw new HttpRequestException("The server sent an incomplete file.");
        }
        catch
        {
            Interlocked.Add(ref channel.Saved, -saved);
            throw;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private async Task<string> Download(SafeFileHandle file, CancellationToken ct)
    {
        Exception? last = null;
        if (Channels.Length > 1)
        {
            foreach (var channel in Channels)
            {
                ct.ThrowIfCancellationRequested();
                channel.State = "Checking server";
                try
                {
                    using var probe = await Send(channel, source, ct, 0, 0);
                    if (probe.StatusCode == HttpStatusCode.OK)
                    {
                        Detail = "The server sent the whole file on one connection.";
                        return await Whole(channel, probe, file, ct);
                    }
                    if (probe.StatusCode != HttpStatusCode.PartialContent)
                    {
                        channel.State = "Ready";
                        Detail = "The server declined a range request.";
                        break;
                    }
                    var total = probe.Content.Headers.ContentRange?.Length;
                    var tag = probe.Headers.ETag;
                    CheckPage(probe);
                    if (tag?.IsWeak == true || tag?.Tag == "*") tag = null;
                    if (total is not > 1 || !IsChunk(probe, 0, 1, total.Value) || (tag == null && expectedHash == null))
                    {
                        channel.State = "Ready";
                        Detail = "The server did not provide a reliable file version for splitting.";
                        break;
                    }
                    var target = probe.RequestMessage!.RequestUri!;
                    string name = SuggestedName(probe);
                    probe.Dispose();
                    Length = total.Value;
                    if (await Chunks(file, target, tag, ct)) return name;
                    Detail = "Range verification failed. Restarted as one stream.";
                    break;
                }
                catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
                {
                    ct.ThrowIfCancellationRequested();
                    last = e;
                    channel.State = "Unavailable";
                    Detail = "Trying another connection.";
                }
            }
        }

        foreach (var channel in Channels.OrderBy(x => x.State == "Unavailable"))
        {
            ct.ThrowIfCancellationRequested();
            channel.State = "Connecting";
            try
            {
                using var response = await Send(channel, source, ct);
                response.EnsureSuccessStatusCode();
                if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException("The server did not return a full file.");
                return await Whole(channel, response, file, ct);
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                channel.State = "Unavailable";
                last = e;
                Detail = "The previous stream stopped. Retrying on another connection.";
            }
        }
        throw new HttpRequestException(last is OperationCanceledException ? "The server timed out. Check the link and your connections." :
            last?.Message ?? "No connection could reach the file.", last);
    }

    async Task<string> Whole(Channel channel, HttpResponseMessage response, SafeFileHandle file, CancellationToken ct)
    {
        CheckPage(response);
        Length = response.Content.Headers.ContentLength ?? -1;
        foreach (var other in Channels)
        {
            other.Saved = 0;
            if (other != channel && other.State != "Unavailable") other.State = "Standby";
        }
        RandomAccess.SetLength(file, 0);
        UsedRanges = false;
        channel.State = "Downloading";
        Phase = "Single connection";
        await Copy(response, channel, file, 0, Length, ct);
        Length = Done;
        channel.State = "Finished";
        return SuggestedName(response);
    }

    async Task<bool> Chunks(SafeFileHandle file, Uri target, EntityTagHeaderValue? tag, CancellationToken ct)
    {
        Phase = "Parallel download";
        Detail = "Each connection takes another piece as soon as it finishes.";
        object gate = new();
        long next = 0;
        Queue<(long Offset, long Size)> retry = new();
        using var group = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = group.Token;
        async Task Worker(Channel ch)
        {
            int chunkSize = (int)Math.Clamp(Length / Channels.Length, 1, 256 * 1024);
            try
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    long start, count;
                    lock (gate)
                    {
                        if (retry.TryDequeue(out var item)) (start, count) = item;
                        else
                        {
                            if (next >= Length) { ch.State = "Finished"; return; }
                            start = next;
                            count = Math.Min(Length - start, chunkSize);
                            next += count;
                        }
                    }
                    var watch = Stopwatch.StartNew();
                    ch.State = "Downloading";
                    try
                    {
                        using var response = await Send(ch, target, token, start, start + count - 1, tag);
                        if (!IsChunk(response, start, count, Length) || (tag != null && !tag.Equals(response.Headers.ETag))
                            || response.RequestMessage!.RequestUri != target)
                            throw new HttpRequestException("The server changed the range or file version.");
                        await Copy(response, ch, file, start, count, token);
                    }
                    catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
                    {
                        token.ThrowIfCancellationRequested();
                        lock (gate) retry.Enqueue((start, count));
                        ch.State = "Unavailable";
                        Detail = "An adapter dropped out. Its unfinished pieces were reassigned.";
                        return;
                    }
                    // Aim for about two seconds per piece, with smaller work near the end.
                    double measured = count * 2 / Math.Max(watch.Elapsed.TotalSeconds, 0.001);
                    lock (gate)
                    {
                        var limit = Math.Clamp((Length - next) / Channels.Length, 128 * 1024, 8 * 1024 * 1024);
                        chunkSize = (int)Math.Clamp(measured, 128 * 1024, limit);
                    }
                }
            }
            catch { group.Cancel(); throw; }
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var live = Channels.Where(x => x.State != "Unavailable").ToArray();
            if (live.Length == 0) return false;
            await Task.WhenAll(live.Select(Worker));
            if (retry.Count == 0 && next == Length)
            {
                UsedRanges = true;
                return true;
            }
            // A slow adapter may have failed after all faster workers ran out of work.
        }
    }

    public void Dispose() { foreach (var channel in Channels) channel.Dispose(); }
}
