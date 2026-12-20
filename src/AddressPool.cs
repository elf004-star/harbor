using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Harbor
{
    // IPv4 addresses are kept in network byte order, most significant octet first.
    internal sealed class AddressPool
    {
        public readonly uint Gateway, Mask, Network, Broadcast;
        public readonly byte[] Hardware;
        readonly Dictionary<uint, long> owners = new Dictionary<uint, long>();

        public AddressPool(uint gateway, uint mask, byte[] hardware)
        {
            Gateway = gateway;
            Mask = mask;
            Hardware = hardware;
            Network = Gateway & Mask;
            Broadcast = Network | ~Mask;
        }

        public static uint Read(byte[] data, int index)
        {
            return (uint)(data[index] << 24 | data[index+1] << 16 | data[index+2] << 8 | data[index+3]);
        }

        public static uint Parse(string text)
        {
            IPAddress address;
            if (!IPAddress.TryParse(text, out address) || address.AddressFamily != AddressFamily.InterNetwork ||
                address.ToString() != text) return 0;
            return Read(address.GetAddressBytes(), 0);
        }

        public static string Format(uint ip)
        {
            return String.Format("{0}.{1}.{2}.{3}", ip >> 24, (ip >> 16) & 255, (ip >> 8) & 255, ip & 255);
        }

        public bool Usable(uint ip)
        {
            return ip > Network && ip < Broadcast && ip != Gateway;
        }

        public void Observe(uint address, long key)
        {
            if (!Usable(address)) return;
            long previous;
            owners[address] = owners.TryGetValue(address, out previous) && previous != key ? -1 : key;
        }

        public bool Busy(uint ip, long key)
        {
            long owner;
            return owners.TryGetValue(ip, out owner) && owner != key;
        }

        public bool Matches(uint ip, long key)
        {
            long owner;
            return owners.TryGetValue(ip, out owner) && owner == key;
        }

        public static AddressPool Create(NetworkInterface adapter, UnicastIPAddressInformation local)
        {
            byte[] mac = adapter.GetPhysicalAddress().GetAddressBytes();
            if (mac.Length != 6 || local.IPv4Mask == null) return null;
            uint mask = Read(local.IPv4Mask.GetAddressBytes(), 0);
            if (mask < 0xffff0000 || mask > 0xfffffffc) return null;
            var pool = new AddressPool(Read(local.Address.GetAddressBytes(), 0), mask, mac);
            pool.ReadNeighbors(adapter.GetIPProperties().GetIPv4Properties().Index);
            return pool;
        }

        [DllImport("iphlpapi.dll")]
        static extern int GetIpNetTable(IntPtr table, ref int length, bool sorted);

        // Only local ARP entries for this hotspot interface. No network probes.
        void ReadNeighbors(int index)
        {
            int length = 0;
            if (GetIpNetTable(IntPtr.Zero, ref length, false) != 122 || length < 4) return;
            IntPtr table = Marshal.AllocHGlobal(length);
            try
            {
                if (GetIpNetTable(table, ref length, false) != 0) return;
                const int rowSize = 24;
                int count = Math.Min(Marshal.ReadInt32(table), (length - 4) / rowSize);
                byte[] row = new byte[rowSize];
                for (int i = 0; i < count; i++)
                {
                    Marshal.Copy(IntPtr.Add(table, 4 + rowSize * i), row, 0, rowSize);
                    if (BitConverter.ToInt32(row, 0) != index || BitConverter.ToInt32(row, 4) != 6 ||
                        BitConverter.ToInt32(row, 20) < 3) continue;
                    long key = 0;
                    for (int j = 8; j < 14; j++) key = (key << 8) | row[j];
                    Observe(Read(row, 16), key);
                }
            }
            finally { Marshal.FreeHGlobal(table); }
        }
    }

    // Shared only for the lifetime of one hotspot. Protect outstanding offers
    // and leases until Windows has learned the client's new address.
    internal sealed class LeaseBook
    {
        sealed class Lease
        {
            public uint Address;
            public long Until;
            public bool Temporary;
        }

        readonly Dictionary<long, Lease> leases = new Dictionary<long, Lease>();
        readonly Dictionary<uint, long> declined = new Dictionary<uint, long>();

        public bool Busy(uint address, long key)
        {
            lock (leases)
            {
                long until;
                if (declined.TryGetValue(address, out until) && until > Manager.Now) return true;
                return leases.Any(p => p.Key != key && p.Value.Address == address && p.Value.Until > Manager.Now);
            }
        }

        public void Hold(long key, uint address, bool temporary, int seconds)
        {
            lock (leases)
            {
                leases[key] = new Lease { Address = address, Until = Manager.Now + seconds * 1000L, Temporary = temporary };
                if (leases.Count > 64)
                    foreach (var old in leases.Where(p => p.Value.Until <= Manager.Now).ToArray()) leases.Remove(old.Key);
            }
        }

        public uint Lookup(long key, bool temporaryOnly)
        {
            lock (leases)
            {
                Lease lease;
                if (!leases.TryGetValue(key, out lease) || lease.Until <= Manager.Now ||
                    (temporaryOnly && !lease.Temporary)) return 0;
                return lease.Address;
            }
        }

        public void End(long key, uint ip, bool conflict)
        {
            lock (leases)
            {
                if (Lookup(key, false) != ip || ip == 0) return;
                leases.Remove(key);
                if (conflict) declined[ip] = Manager.Now + 600000;
            }
        }
    }
}
