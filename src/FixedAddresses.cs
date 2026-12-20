using System;
using System.Collections.Generic;
using System.Linq;

namespace Harbor
{
    internal enum AddressIssue
    {
        None, NetworkUnavailable, InvalidAddress, Gateway, SubnetBoundary, OutsideSubnet,
        Reserved, Neighbor, Offer, Lease, Declined
    }

    internal sealed class FixedAddresses
    {
        public readonly LeaseBook Leases;
        public AddressPool Pool { get; set; }
        public bool Ready { get; set; }
        readonly Dictionary<long, uint> reservations = new Dictionary<long, uint>();

        public FixedAddresses(LeaseBook leases)
        {
            Leases = leases;
        }

        public void Reserve(long key, string value)
        {
            Reserve(key, AddressPool.Parse(value));
        }

        public void Reserve(long key, uint address)
        {
            if (address != 0) reservations[key] = address;
            else reservations.Remove(key);
        }

        public uint ReservedFor(long key)
        {
            uint address;
            return reservations.TryGetValue(key, out address) ? address : 0;
        }

        public AddressIssue Check(long key, string value)
        {
            if (String.IsNullOrEmpty(value)) return AddressIssue.None;
            uint address = AddressPool.Parse(value);
            if (!Ready) return AddressIssue.NetworkUnavailable;
            if (address == 0 && value != "0.0.0.0") return AddressIssue.InvalidAddress;
            return Check(key, address);
        }

        public AddressIssue Check(long key, uint address)
        {
            if (!Ready) return AddressIssue.NetworkUnavailable;
            if (address == Pool.Gateway) return AddressIssue.Gateway;
            if (address == Pool.Network || address == Pool.Broadcast) return AddressIssue.SubnetBoundary;
            if (!Pool.Usable(address)) return AddressIssue.OutsideSubnet;
            if (ReservedForOther(key, address)) return AddressIssue.Reserved;
            if (Pool.Busy(address, key)) return AddressIssue.Neighbor;
            return Leases.Check(address, key);
        }

        public bool ReservedForOther(long key, uint address)
        {
            return reservations.Any(p => p.Key != key && p.Value == address);
        }

        public uint[] Confirmed(long key, bool online)
        {
            return online && Ready ? Pool.AddressesOf(key) : new uint[0];
        }

        public string Status(Device device, uint[] confirmed, AddressIssue issue)
        {
            if (String.IsNullOrEmpty(device.FixedIp)) return "automatic";
            if (issue != AddressIssue.None) return BlockingState(issue);
            if (!device.Online) return "offline";
            if (confirmed.Contains(AddressPool.Parse(device.FixedIp))) return "matched";
            return confirmed.Length == 1 ? "renew" : "unconfirmed";
        }

        public static string BlockingState(AddressIssue issue)
        {
            switch (issue)
            {
                case AddressIssue.None: return null;
                case AddressIssue.Reserved:
                case AddressIssue.Neighbor: return "conflict";
                case AddressIssue.Offer:
                case AddressIssue.Lease:
                case AddressIssue.Declined: return "held";
                case AddressIssue.NetworkUnavailable: return "network";
                case AddressIssue.OutsideSubnet: return "outside";
                default: return "invalid";
            }
        }

        public static string Explain(AddressIssue issue)
        {
            switch (issue)
            {
                case AddressIssue.NetworkUnavailable: return "等待热点网络就绪";
                case AddressIssue.InvalidAddress: return "请输入完整的 IPv4 地址";
                case AddressIssue.Gateway: return "该地址是热点网关";
                case AddressIssue.SubnetBoundary: return "该地址是热点网络地址或广播地址";
                case AddressIssue.OutsideSubnet: return "该地址不在当前热点网段";
                case AddressIssue.Reserved: return "该 IP 已为其他设备保留";
                case AddressIssue.Neighbor: return "邻居记录显示另一台设备正在使用该 IP";
                case AddressIssue.Offer: return "该 IP 已向另一台设备发出 DHCP Offer";
                case AddressIssue.Lease: return "另一台设备的 DHCP 租约尚未到期";
                case AddressIssue.Declined: return "该 IP 处于 DHCP DECLINE 保护期";
                default: return "";
            }
        }
    }
}
