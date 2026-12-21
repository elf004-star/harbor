using System;
using System.Collections.Generic;

namespace Harbor
{
    // Clients seen on the hotspot adapter. Windows' tethering client list only
    // tracks DHCP leases handled by ICS, so devices whose DHCP is answered
    // locally (fixed IP) would otherwise stay invisible.
    internal sealed class ObservedClients
    {
        public const long Timeout = 120000;
        sealed class Entry
        {
            public long Seen;
            public uint Address;
        }

        readonly Dictionary<long, Entry> clients = new Dictionary<long, Entry>();

        internal static bool Client(long key)
        {
            return key > 0 && (key & 0x010000000000L) == 0;
        }

        public void Touch(long key, uint address = 0)
        {
            Touch(key, address, Manager.Now);
        }

        public void Touch(long key, uint address, long now)
        {
            if (!Client(key)) return;
            lock (clients)
            {
                Entry entry;
                if (!clients.TryGetValue(key, out entry))
                    clients[key] = new Entry { Seen = now, Address = address };
                else
                {
                    entry.Seen = now;
                    if (address != 0) entry.Address = address;
                }
            }
        }

        public Peer[] Active(long now, long timeout)
        {
            lock (clients)
            {
                var active = new List<Peer>();
                var expired = new List<long>();
                foreach (var pair in clients)
                {
                    if (now - pair.Value.Seen > timeout)
                    {
                        expired.Add(pair.Key);
                        continue;
                    }
                    active.Add(new Peer {
                        Key = pair.Key, Name = "",
                        Ip = pair.Value.Address == 0 ? "" : AddressPool.Format(pair.Value.Address)
                    });
                }
                foreach (long key in expired) clients.Remove(key);
                return active.ToArray();
            }
        }

        public void ForgetThrough(long key, long time)
        {
            lock (clients)
            {
                Entry entry;
                if (clients.TryGetValue(key, out entry) && entry.Seen <= time)
                    clients.Remove(key);
            }
        }

        public void Clear()
        {
            lock (clients) clients.Clear();
        }
    }
}
