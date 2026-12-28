using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace Linkflow;

public record WifiChoice(string AdapterName, Guid AdapterId, string Ssid, string? Profile,
    int Signal, bool Secure, bool Connected);

/// <summary>Uses the Windows WLAN service. Credentials always stay with Windows.</summary>
public static class WifiService
{
    private const uint Acm = 8, ScanComplete = 7, ScanFailed = 8;
    private const uint Infrastructure = 1, IsConnected = 1, HasProfile = 2;

    public static Task<IReadOnlyList<WifiChoice>> ScanAsync() => Task.Run<IReadOnlyList<WifiChoice>>(async () =>
    {
        Check(WlanOpenHandle(2, 0, out _, out var handle));
        NotificationCallback? callback = null;
        try
        {
            Check(WlanEnumInterfaces(handle, 0, out var raw));
            var adapters = ReadList<InterfaceInfo>(raw);
            if (adapters.Length == 0)
                throw new InvalidOperationException("No Wi-Fi adapter found. Enable Wi-Fi or plug in an adapter.");

            var names = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => Guid.TryParse(n.Id, out _)).ToDictionary(n => Guid.Parse(n.Id), n => n.Name);
            var scans = adapters.ToDictionary(a => a.Id,
                _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
            callback = (in Notification notification, nint context) =>
            {
                if (notification.Source == Acm && notification.Code is ScanComplete or ScanFailed &&
                    scans.TryGetValue(notification.Id, out var scan))
                    scan.TrySetResult(notification.Code == ScanComplete);
            };
            Check(WlanRegisterNotification(handle, Acm, 0, callback, 0, 0, out _));
            // Scan all radios in parallel. Drivers may drop notifications, so also
            // query the Windows list after the documented four-second scan timeout.
            uint error = 0;
            foreach (var adapter in adapters)
            {
                var status = WlanScan(handle, adapter.Id, 0, 0, 0);
                if (status == 0) continue;
                error = status;
                scans[adapter.Id].TrySetResult(false);
            }
            var all = Task.WhenAll(scans.Values.Select(s => s.Task));
            await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(4)));

            var choices = new List<WifiChoice>();
            foreach (var adapter in adapters)
            {
                var task = scans[adapter.Id].Task;
                if (task.IsCompletedSuccessfully && !task.Result)
                {
                    if (error == 0) error = 31; // ERROR_GEN_FAILURE
                    continue;
                }
                var name = names.GetValueOrDefault(adapter.Id, adapter.Description);
                var status = Available(handle, adapter.Id, name, choices);
                if (status != 0) error = status;
            }
            // A disabled or unplugged second radio must not hide a working one.
            if (choices.Count == 0) Check(error);
            return choices.OrderBy(c => c.AdapterName).ThenByDescending(c => c.Connected)
                .ThenByDescending(c => c.Signal).ThenBy(c => c.Ssid).ToArray();
        }
        finally
        {
            WlanCloseHandle(handle, 0);
            GC.KeepAlive(callback);
        }
    });

    public static Task ConnectAsync(WifiChoice choice) => Task.Run(async () =>
    {
        ArgumentNullException.ThrowIfNull(choice);
        if (string.IsNullOrEmpty(choice.Profile))
            throw new InvalidOperationException("Join this network in Windows Wi-Fi settings first, then scan again.");

        Check(WlanOpenHandle(2, 0, out _, out var handle));
        try
        {
            WifiChoice? Current()
            {
                var visible = new List<WifiChoice>();
                Check(Available(handle, choice.AdapterId, choice.AdapterName, visible));
                return visible.FirstOrDefault(c => c.Profile == choice.Profile &&
                    c.Ssid == choice.Ssid && c.Secure == choice.Secure);
            }

            var selected = Current() ?? throw new InvalidOperationException(
                "The saved network is no longer available on this adapter. Scan again.");
            if (selected.Connected) return;

            var parameters = new ConnectionParameters { Profile = choice.Profile, BssType = Infrastructure };
            var result = WlanConnect(handle, choice.AdapterId, in parameters, 0);
            if (result == 5)
                throw new InvalidOperationException("Windows denied access to this profile. Connect in Wi-Fi settings.");
            Check(result);
            // WlanConnect only queues the request. Verify the selected adapter and
            // profile instead of treating request acceptance as successful association.
            for (int attempt = 0; attempt < 40; attempt++)
            {
                await Task.Delay(500);
                if (Current()?.Connected == true) return;
            }
            throw new TimeoutException("Windows could not confirm the connection. Check the network in Wi-Fi settings.");
        }
        finally { WlanCloseHandle(handle, 0); }
    });

    private static uint Available(nint handle, Guid id, string name, List<WifiChoice> destination)
    {
        uint status = WlanGetAvailableNetworkList(handle, id, 0, 0, out var raw);
        if (status != 0) return status;
        foreach (var network in ReadList<AvailableNetwork>(raw))
        {
            if (network.BssType != Infrastructure || network.SsidLength is 0 or > 32) continue;
            string ssid = Encoding.UTF8.GetString(network.Ssid, 0, (int)network.SsidLength);
            // SSIDs are arbitrary bytes. Keep control characters out of the UI.
            if (ssid.Any(c => char.IsControl(c) || c is '\uFFFD' or '\u2028' or '\u2029' ||
                char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
                ssid = "SSID 0x" + Convert.ToHexString(network.Ssid.AsSpan(0, (int)network.SsidLength));
            var saved = (network.Flags & HasProfile) != 0 && network.Profile.Length != 0;
            destination.Add(new WifiChoice(name, id, ssid, saved ? network.Profile : null,
                (int)Math.Min(network.Signal, 100u), network.Secure != 0, (network.Flags & IsConnected) != 0));
        }
        return 0;
    }

    private static T[] ReadList<T>(nint list) where T : struct
    {
        try
        {
            var items = new T[Marshal.ReadInt32(list)];
            int stride = Marshal.SizeOf<T>();
            // WLAN lists start with a DWORD count and DWORD index.
            for (int i = 0; i < items.Length; i++)
                items[i] = Marshal.PtrToStructure<T>(list + 8 + i * stride);
            return items;
        }
        finally { WlanFreeMemory(list); }
    }

    private static void Check(uint code)
    {
        if (code == 0) return;
        throw new InvalidOperationException(code switch
        {
            5 => "Windows blocked Wi-Fi scanning. Check Settings → Privacy & security → Location, including desktop app access.",
            31 or 0x80342002 => "Could not scan. Turn on Wi-Fi, turn off airplane mode and try again.",
            1062 or 1068 => "Windows WLAN AutoConfig is not running. Check Wi-Fi in Windows Settings.",
            1167 or 1168 => "Wi-Fi adapter unavailable. Reconnect it and scan again.",
            _ => "Wi-Fi error. " + new Win32Exception(unchecked((int)code)).Message
        });
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct InterfaceInfo
    {
        public Guid Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Description;
        public uint State;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AvailableNetwork
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Profile;
        public uint SsidLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] Ssid;
        public uint BssType, BssidCount, Connectable, Reason, PhyCount;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public uint[] PhyTypes;
        public uint MorePhyTypes, Signal, Secure, Authentication, Cipher, Flags, Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ConnectionParameters
    {
        public uint Mode; // wlan_connection_mode_profile = 0
        [MarshalAs(UnmanagedType.LPWStr)] public string Profile;
        public nint Ssid, BssidList;
        public uint BssType, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Notification
    {
        public uint Source, Code;
        public Guid Id;
        public uint Size;
        public nint Data;
    }

    private delegate void NotificationCallback(in Notification notification, nint context);
    private const string Wlan = "wlanapi.dll";
    [DllImport(Wlan)] private static extern uint WlanOpenHandle(uint version, nint reserved, out uint negotiated, out nint handle);
    [DllImport(Wlan)] private static extern uint WlanCloseHandle(nint handle, nint reserved);
    [DllImport(Wlan)] private static extern void WlanFreeMemory(nint pointer);
    [DllImport(Wlan)] private static extern uint WlanEnumInterfaces(nint handle, nint reserved, out nint list);
    [DllImport(Wlan)] private static extern uint WlanScan(nint handle, in Guid id, nint ssid, nint ie, nint reserved);
    [DllImport(Wlan)] private static extern uint WlanRegisterNotification(nint handle, uint source, int ignoreDuplicates,
        NotificationCallback callback, nint context, nint reserved, out uint previous);
    [DllImport(Wlan)] private static extern uint WlanGetAvailableNetworkList(nint handle, in Guid id, uint flags,
        nint reserved, out nint list);
    [DllImport(Wlan)] private static extern uint WlanConnect(nint handle, in Guid id, in ConnectionParameters parameters, nint reserved);
}
