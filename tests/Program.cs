using System.Net;
using System.Net.NetworkInformation;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Linkflow;

const string hash = "f9834d8f45376e9bc7061f823c525fc05db80d626feae87f62d898750cb5031f";
var actual = Link.Find();
foreach (var link in actual) Console.WriteLine($"{link.Name} ({link.Index}) ready={link.Ready}");
var folder = Directory.CreateDirectory(Path.Combine(Environment.CurrentDirectory,"run-"+Guid.NewGuid().ToString("N")));
if (args.Length > 0)
{
    try
    {
        using var t = new Transfer(new Uri(args[0]),folder.FullName, "live.bin",actual.Where(l=>l.Ready).Take(1));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var path = await t.RunAsync(cts.Token);
        Console.WriteLine($"Live: {t.Phase} {t.Done} bytes, Internet zone={t.ZoneMarked}, SHA-256={Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))}");
        File.Delete(path);
    }
    finally { folder.Delete(); }
    return;
}
var links = Enumerable.Range(2,3).Select(i => new Link(i.ToString(),$"Test {i}","loopback",false,NetworkInterface.LoopbackInterfaceIndex,IPAddress.Parse($"127.0.0.{i}"))).ToArray();
using var proc = Process.Start(new ProcessStartInfo("py","-3 fixture.py") { RedirectStandardOutput=true, UseShellExecute=false,CreateNoWindow=true })!;
var url = await proc.StandardOutput.ReadLineAsync() ?? throw new Exception("Fixture unavailable.");
using var client = new HttpClient(new HttpClientHandler {UseProxy=false});
void Require(bool ok, string info) { if (!ok) throw new Exception(info); }
Console.WriteLine(url);
try
{
    var sentinel = Path.Combine(folder.FullName,"sample.bin");
    File.WriteAllText(sentinel,"original");
    foreach (var route in new[]{"range","interrupt","redirect","no-range","no-validator","invalid-range","change","unknown","slow","bad-hash","missing","single","three","checked","page"})
    {
        await client.PostAsync(url + "/reset",null);
        var endpoint = route switch {"single" or "bad-hash" or "three" => "range", "checked" => "no-validator", _ => route};
        using var job = new Transfer(new Uri($"{url}/{endpoint}?unique=1"),folder.FullName,"sample.bin",
             links.Take(route switch {"single"=>1, "three"=>3, _=>2}), route == "bad-hash"?new string('0',64):route is "range" or "checked"?hash:null);
        using var stop = new CancellationTokenSource(route=="slow"?400:30000);
        try
        {
            string path = await job.RunAsync(stop.Token);
            Require(route is not ("slow" or "bad-hash" or "missing" or "page"),"Unexpected success");
            Require(Path.GetFileName(path)=="sample (1).bin","Collision");
            var digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
            Require(digest.Equals(hash,StringComparison.OrdinalIgnoreCase), "Content mismatch");
            Require(job.Done==8388608 && job.Length==job.Done,"Wrong size");
            Require(job.ZoneMarked && File.ReadAllText(path+":Zone.Identifier").Contains("ZoneId=3"), "Missing Internet zone");
            var stats=JsonNode.Parse(await client.GetStringAsync(url+"/stats"))![route=="redirect"?"/range":"/"+endpoint]!;
            Require(job.UsedRanges == (route is "range" or "interrupt" or "redirect" or "three" or "checked"), "Unexpected mode");
            if (job.UsedRanges)
            {
                Require((int)stats["max_sources"]! == job.Channels.Length,"No concurrent links");
                if (route=="interrupt") Require((int)stats["drops"]! > 0 && job.Channels[0].Saved==0, "No interruption");
                else Require(job.Channels.All(c=>c.Saved>0),"No useful data on one link");
            }
            File.Delete(path);
        }
        catch (OperationCanceledException) when (route=="slow") { Require(job.Channels.Sum(c=>c.Received)>0,"Cancelled before receiving any data"); }
        catch (InvalidDataException) when (route is "bad-hash" or "page") { }
        catch (HttpRequestException) when (route=="missing") { }
        Require(File.ReadAllText(sentinel) == "original" && folder.GetFiles().Length==1,"Overwritten or partial file");
        Console.WriteLine($"PASS {route,-14} {string.Join(" / ",job.Channels.Select(c=>c.Saved))}   {job.Detail}");
    }
    File.Delete(sentinel);
    folder.Delete();
}
finally
{
    await client.PostAsync(url+"/stop",null);
    if(!proc.WaitForExit(5000)) proc.Kill();
}
