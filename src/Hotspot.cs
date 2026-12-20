using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Windows.Networking;
using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;

namespace Harbor
{
    internal sealed class Peer
    {
        public long Key;
        public string Name;
        public string Ip;

        public static string Address(long key)
        {
            string hex = key.ToString("X12");
            return String.Join(":", Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2)));
        }
    }

    internal sealed class Hotspot
    {
        public bool On;
        public int Capacity;
        public int? ClientCount;
        public long PeerSnapshotTime;
        public string Ssid;
        public NetworkInterface Adapter;
        public AddressPool Pool;
        public readonly List<Peer> Peers = new List<Peer>();

        public static Hotspot Read(string previousAdapter)
        {
            var profile = NetworkInformation.GetInternetConnectionProfile();
            if (profile == null) throw new InvalidOperationException("Windows 暂时没有可用的上游网络");
            var manager = NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
            var state = manager.TetheringOperationalState;
            if (state != TetheringOperationalState.On && state != TetheringOperationalState.Off)
                throw new InvalidOperationException("Windows 尚未确认热点状态");
            var result = new Hotspot {
                On = state == TetheringOperationalState.On,
                Capacity = (int)manager.MaxClientCount
            };
            if (!result.On) return result;
            try { result.Ssid = manager.GetCurrentAccessPointConfiguration().Ssid; }
            catch (Exception) { result.Ssid = ""; }

            result.PeerSnapshotTime = Manager.Now;
            foreach (var client in manager.GetTetheringClients())
            {
                string hex = client.MacAddress.Replace(":", "").Replace("-", "");
                if (hex.Length != 12) continue;
                long key = Convert.ToInt64(hex, 16);
                if (result.Peers.Any(p => p.Key == key)) continue;
                var peer = new Peer { Key = key, Ip = "", Name = "" };
                foreach (var host in client.HostNames)
                {
                    if (host.Type == HostNameType.Ipv4) peer.Ip = host.DisplayName;
                    if (host.Type == HostNameType.DomainName) peer.Name = host.DisplayName;
                }
                result.Peers.Add(peer);
            }
            result.ClientCount = (int)manager.ClientCount;

            var candidates = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                    n.Description.IndexOf("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase) >= 0)
                .Select(n => new {
                    Adapter = n,
                    Addresses = n.GetIPProperties().UnicastAddresses.Where(a =>
                        a.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !a.Address.ToString().StartsWith("169.254.")).ToArray()
                })
                .Where(candidate => candidate.Addresses.Length > 0).ToArray();
            var clients = result.Peers.Where(p => p.Ip != "").ToArray();
            var matches = candidates.Select(candidate => new {
                candidate.Adapter,
                Addresses = candidate.Addresses.Where(a => clients.All(p => InSubnet(a, p.Ip))).ToArray()
            }).Where(candidate => candidate.Addresses.Length > 0).ToArray();
            if (matches.Length != 1 || matches[0].Addresses.Length != 1)
            {
                // A stale client address can outlive a subnet change on the known adapter.
                var previous = candidates.Where(candidate => candidate.Adapter.Id == previousAdapter &&
                    candidate.Addresses.Length == 1).ToArray();
                if (previous.Length == 1) matches = previous;
            }
            if (matches.Length == 1)
            {
                result.Adapter = matches[0].Adapter;
                if (matches[0].Addresses.Length == 1)
                    result.Pool = AddressPool.Create(result.Adapter, matches[0].Addresses[0]);
            }
            return result;
        }

        static bool InSubnet(UnicastIPAddressInformation local, string address)
        {
            if (local.IPv4Mask == null) return false;
            byte[] mask = local.IPv4Mask.GetAddressBytes();
            byte[] host = local.Address.GetAddressBytes();
            byte[] other = IPAddress.Parse(address).GetAddressBytes();
            for (int i = 0; i < 4; i++)
                if ((host[i] & mask[i]) != (other[i] & mask[i])) return false;
            return true;
        }
    }
}
