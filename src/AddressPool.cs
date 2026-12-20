using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        public bool NeighborsReady { get; private set; }
        readonly Dictionary<uint, long> owners = new Dictionary<uint, long>();

        public AddressPool(uint gateway, uint mask, byte[] hardware, bool neighborsReady = true)
        {
            Gateway = gateway;
            Mask = mask;
            Hardware = hardware;
            NeighborsReady = neighborsReady;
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

        public uint[] AddressesOf(long key)
        {
            return owners.Where(p => p.Value == key).Select(p => p.Key).ToArray();
        }

        public static AddressPool Create(NetworkInterface adapter, UnicastIPAddressInformation local)
        {
            byte[] mac = adapter.GetPhysicalAddress().GetAddressBytes();
            if (mac.Length != 6 || local.IPv4Mask == null) return null;
            uint mask = Read(local.IPv4Mask.GetAddressBytes(), 0);
            if (mask < 0xffff0000 || mask > 0xfffffffc) return null;
            var pool = new AddressPool(Read(local.Address.GetAddressBytes(), 0), mask, mac);
            pool.NeighborsReady = pool.ReadNeighbors(adapter.GetIPProperties().GetIPv4Properties().Index);
            return pool;
        }

        [DllImport("iphlpapi.dll")]
        static extern int GetIpNetTable(IntPtr table, ref int length, bool sorted);

        // Only local ARP entries for this hotspot interface. No network probes.
        bool ReadNeighbors(int index)
        {
            const int InsufficientBuffer = 122, NoData = 232;
            int length = 0;
            int result = GetIpNetTable(IntPtr.Zero, ref length, false);
            if (result == NoData) return true;
            if (result != InsufficientBuffer || length < 4) return false;
            IntPtr table = Marshal.AllocHGlobal(length);
            try
            {
                result = GetIpNetTable(table, ref length, false);
                if (result == NoData) return true;
                if (result != 0 || length < 4) return false;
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
                return true;
            }
            finally { Marshal.FreeHGlobal(table); }
        }
    }

    // Access is serialized by the fixed IP module's caller. A new Offer must
    // neither replace an existing lease nor shorten its protection.
    internal sealed class LeaseBook
    {
        sealed class Allocation
        {
            public long OfferUntil, LeaseUntil, SuggestedUntil;
            public bool TemporaryOffer, TemporaryLease, LocalLease;
            public bool Active(long now) { return OfferUntil > now || LeaseUntil > now; }
            public bool Temporary(long now)
            {
                return (TemporaryOffer && OfferUntil > now) || (TemporaryLease && LeaseUntil > now);
            }
        }

        readonly Dictionary<Tuple<long, uint>, Allocation> allocations =
            new Dictionary<Tuple<long, uint>, Allocation>();
        readonly Dictionary<uint, long> declined = new Dictionary<uint, long>();
        readonly Func<long> now;

        public LeaseBook(Func<long> now = null)
        {
            var clock = Stopwatch.StartNew();
            this.now = now ?? (() => clock.ElapsedMilliseconds);
        }

        public void Clear()
        {
            allocations.Clear();
            declined.Clear();
        }

        public AddressIssue Check(uint address, long key)
        {
            long time = now(), until;
            if (declined.TryGetValue(address, out until) && until > time) return AddressIssue.Declined;
            var issue = AddressIssue.None;
            foreach (var pair in allocations)
            {
                if (pair.Key.Item1 == key || pair.Key.Item2 != address) continue;
                if (pair.Value.LeaseUntil > time) return AddressIssue.Lease;
                if (pair.Value.OfferUntil > time) issue = AddressIssue.Offer;
            }
            return issue;
        }

        public void Offer(long key, uint address, bool temporary = false)
        {
            long time = now();
            var entry = GetAllocation(key, address, time);
            entry.SuggestedUntil = 0;
            entry.OfferUntil = time + 60000;
            entry.TemporaryOffer = temporary;
        }

        public void Acknowledge(long key, uint address, uint seconds, bool temporary = false, bool local = false)
        {
            long time = now();
            var entry = GetAllocation(key, address, time);
            entry.SuggestedUntil = 0;
            entry.OfferUntil = 0;
            entry.LeaseUntil = time + seconds * 1000L;
            entry.LocalLease = local;
            entry.TemporaryLease = temporary;
        }

        public void SuggestTemporary(long key, uint address)
        {
            long time = now();
            GetAllocation(key, address, time).SuggestedUntil = time + 60000;
        }

        Allocation GetAllocation(long key, uint address, long time)
        {
            if (allocations.Count > 64)
                foreach (var old in allocations.Where(p => !p.Value.Active(time) && p.Value.SuggestedUntil <= time).ToArray())
                    allocations.Remove(old.Key);
            var id = Tuple.Create(key, address);
            Allocation entry;
            if (!allocations.TryGetValue(id, out entry)) allocations.Add(id, entry = new Allocation());
            return entry;
        }

        public uint TemporaryFor(long key, Func<uint, bool> available)
        {
            long time = now();
            return allocations.Where(p => p.Key.Item1 == key &&
                    (p.Value.SuggestedUntil > time || p.Value.Temporary(time)))
                .OrderByDescending(p => p.Value.Temporary(time))
                .ThenByDescending(p => Math.Max(p.Value.LeaseUntil, p.Value.OfferUntil))
                .Select(p => p.Key.Item2).FirstOrDefault(available);
        }

        public bool LocalLease(long key, uint address)
        {
            Allocation entry;
            return allocations.TryGetValue(Tuple.Create(key, address), out entry) && entry.LocalLease &&
                entry.LeaseUntil > now();
        }

        public void End(long key, uint ip, bool conflict)
        {
            var id = Tuple.Create(key, ip);
            long time = now();
            Allocation entry;
            if (!allocations.TryGetValue(id, out entry) || !entry.Active(time)) return;
            allocations.Remove(id);
            if (!conflict) return;
            foreach (var old in declined.Where(p => p.Value <= time).ToArray()) declined.Remove(old.Key);
            declined[ip] = time + 600000;
        }
    }
}
