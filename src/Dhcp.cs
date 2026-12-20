using System;
using System.Collections.Generic;
using System.Linq;

namespace Harbor
{
    // This service owns only explicitly reserved leases on the local hotspot.
    // Other requests go to Windows ICS. See RFC 2131 §4.1, §4.3 and RFC 6842.
    internal sealed class Dhcp
    {
        const int Discover = 1, Offer = 2, Request = 3, Decline = 4, Ack = 5, Nak = 6, Release = 7;
        const int LeaseSeconds = 3600;
        const uint Cookie = 0x63825363;
        readonly AddressPool pool;
        readonly LeaseBook book;
        readonly Dictionary<long, uint> fixedAddresses;
        readonly Dictionary<uint, long> owners;
        readonly ObservedClients observed;

        public Dhcp(AddressPool pool, LeaseBook book, Dictionary<long, uint> assignments, ObservedClients observed = null)
        {
            this.pool = pool;
            this.book = book;
            this.observed = observed;
            fixedAddresses = assignments;
            owners = assignments.ToDictionary(pair => pair.Value, pair => pair.Key);
        }

        static int Read16(byte[] frame, int offset)
        {
            return frame[offset] * 256 + frame[offset + 1];
        }

        static long Mac(byte[] frame, int offset)
        {
            long key = 0;
            for (int i = 0; i < 6; i++) key = (key << 8) | frame[offset + i];
            return key;
        }

        sealed class Message
        {
            public int Type, Start;
            public long Key;
            public uint Current, Requested, Server;
            public byte[] ClientId;
        }

        Message Parse(byte[] frame, bool outbound)
        {
            if (frame.Length < 14 + 20 + 8 + 240 || Read16(frame, 12) != 0x0800 ||
                frame[14] >> 4 != 4 || frame[23] != 17 || (Read16(frame, 20) & 0x3fff) != 0) return null;
            int udp = 14 + (frame[14] & 15) * 4;
            int end = udp + Read16(frame, udp + 4);
            int start = udp + 8;
            if (udp < 34 || end > frame.Length || end > 14 + Read16(frame, 16) || end < start + 240 ||
                Read16(frame, udp) != (outbound ? 67 : 68) || Read16(frame, udp + 2) != (outbound ? 68 : 67) ||
                frame[start] != (outbound ? 2 : 1) || frame[start+1] != 1 || frame[start+2] != 6 ||
                AddressPool.Read(frame, start+24) != 0 || AddressPool.Read(frame, start+236) != Cookie) return null;

            long key = Mac(frame, start + 28);
            if (key == 0 || (key & 0x010000000000L) != 0) return null;
            if (outbound)
            {
                if (Mac(frame, 6) != Mac(pool.Hardware, 0) || AddressPool.Read(frame, 26) != pool.Gateway) return null;
            }
            else
            {
                uint destination = AddressPool.Read(frame, 30);
                if (Mac(frame, 6) != key || (destination != uint.MaxValue && destination != pool.Gateway &&
                    destination != pool.Broadcast)) return null;
            }

            var message = new Message { Start = start, Key = key, Current = AddressPool.Read(frame, start + 12) };
            int index = start + 240;
            while (index < end)
            {
                int code = frame[index++];
                if (code == 0) continue;
                if (code == 255) return message;
                if (index >= end) return null;
                int size = frame[index++];
                if (index + size > end) return null;
                if (code == 53 && size == 1) message.Type = frame[index];
                if (code == 50 && size == 4) message.Requested = AddressPool.Read(frame, index);
                if (code == 54 && size == 4) message.Server = AddressPool.Read(frame, index);
                if (code == 61 && size >= 2)
                {
                    message.ClientId = new byte[size];
                    Array.Copy(frame, index, message.ClientId, 0, size);
                }
                index += size;
            }
            return null;
        }

        bool Unavailable(uint address, long key)
        {
            long owner;
            return !pool.Usable(address) || pool.Busy(address, key) || book.Busy(address, key) ||
                (owners.TryGetValue(address, out owner) && owner != key);
        }

        // If Windows happens to offer a reserved address to another device,
        // withhold that offer and service this client's retry from the free pool.
        bool CheckWindowsLease(Message message, byte[] frame)
        {
            if (message.Type != Offer && message.Type != Ack) return false;
            uint address = AddressPool.Read(frame, message.Start + 16);
            long key = message.Key;
            if (!pool.Usable(address)) return false;
            long owner;
            bool reservedForOther = owners.TryGetValue(address, out owner) && owner != key;
            if (!reservedForOther && !book.Busy(address, key))
            {
                // Remember in-flight Windows addresses for collision checks only.
                book.Hold(key, address, false, message.Type == Offer ? 60 : LeaseSeconds);
                return false;
            }
            if (pool.Matches(address, key)) return false;
            if (fixedAddresses.ContainsKey(key) && !Unavailable(fixedAddresses[key], key)) return true;
            uint previous = book.Lookup(key, true);
            if (previous != 0 && !Unavailable(previous, key)) return true;
            for (uint candidate = pool.Broadcast - 1; candidate > pool.Network; candidate--)
            {
                if (Unavailable(candidate, key)) continue;
                book.Hold(key, candidate, true, 60);
                break;
            }
            return true;
        }

        // A true result consumes the frame. Only direct DHCP client messages can
        // produce a local response, and it always uses the hotspot's own gateway.
        public bool Handle(byte[] frame, bool outbound, out byte[] response)
        {
            response = null;
            Message message = Parse(frame, outbound);
            if (message == null || (message.Server != 0 && message.Server != pool.Gateway)) return false;
            if (outbound) return CheckWindowsLease(message, frame);
            long key = message.Key;
            uint target;
            bool temporary = !fixedAddresses.TryGetValue(key, out target) || Unavailable(target, key);
            if (temporary) target = book.Lookup(key, true);
            if (target == 0) return false;
            if (message.Type == Decline || message.Type == Release)
            {
                bool conflict = message.Type == Decline;
                book.End(key, conflict ? message.Requested : message.Current, conflict);
                return false;
            }
            if (message.Type != Discover && message.Type != Request) return false;
            if (Unavailable(target, key)) return false;
            uint requested = message.Requested == 0 ? message.Current : message.Requested;
            int kind = message.Type == Discover ? Offer : requested == target ? Ack : Nak;
            if (kind != Nak)
            {
                book.Hold(key, target, temporary, kind == Ack ? LeaseSeconds : 60);
                if (observed != null) observed.Touch(key, target);
            }
            response = Reply(frame, message, target, kind);
            return true;
        }

        static void Write16(byte[] data, int index, int value)
        {
            data[index] = (byte)(value >> 8);
            data[index+1] = (byte)value;
        }

        static void Write32(byte[] data, int index, uint value)
        {
            Write16(data, index, (int)(value >> 16));
            Write16(data, index + 2, (int)value);
        }

        static void Option(List<byte> options, byte number, uint value)
        {
            options.Add(number);
            options.Add(4);
            options.Add((byte)(value >> 24));
            options.Add((byte)(value >> 16));
            options.Add((byte)(value >> 8));
            options.Add((byte)value);
        }

        byte[] Reply(byte[] request, Message msg, uint target, int kind)
        {
            var options = new List<byte> { 53, 1, (byte)kind };
            Option(options, 54, pool.Gateway);
            if (msg.ClientId != null)
            {
                options.Add(61);
                options.Add((byte)msg.ClientId.Length);
                options.AddRange(msg.ClientId);
            }
            if (kind != Nak)
            {
                Option(options, 51, LeaseSeconds);
                Option(options, 1, pool.Mask);
                Option(options, 3, pool.Gateway);
                Option(options, 6, pool.Gateway);
                Option(options, 28, pool.Broadcast);
            }
            options.Add(255);

            const int start = 42;
            int length = start + Math.Max(300, 240 + options.Count);
            var frame = new byte[length];
            bool broadcast = kind == Nak || (msg.Current == 0 && (request[msg.Start+10] & 128) != 0);
            if (broadcast)
                for (int i = 0; i < 6; i++) frame[i] = 255;
            else Array.Copy(request, 6, frame, 0, 6);
            Array.Copy(pool.Hardware, 0, frame, 6, 6);
            Write16(frame, 12, 0x0800);
            frame[14] = 0x45;
            Write16(frame, 16, length - 14);
            frame[22] = 64;
            frame[23] = 17;
            Write32(frame, 26, pool.Gateway);
            Write32(frame, 30, broadcast ? uint.MaxValue : target);
            Write16(frame, 34, 67);
            Write16(frame, 36, 68);
            Write16(frame, 38, length - 34);

            frame[start] = 2;
            frame[start+1] = 1;
            frame[start+2] = 6;
            Array.Copy(request, msg.Start+4, frame, start+4, 4);
            Array.Copy(request, msg.Start+10, frame, start+10, 2);
            if (kind == Ack) Write32(frame, start+12, msg.Current);
            if (kind != Nak) Write32(frame, start+16, target);
            Array.Copy(request, msg.Start+28, frame, start+28, 6);
            Write32(frame, start+236, Cookie);
            options.CopyTo(frame, start+240);

            Write16(frame, 24, Checksum(frame, 14, 20, 0));
            int udp = Checksum(frame, 26, length - 26, 17 + length - 34);
            Write16(frame, 40, udp == 0 ? 65535 : udp);
            return frame;
        }

        static int Checksum(byte[] frame, int offset, int size, int sum)
        {
            int end = offset + size;
            for (int i = offset; i < end; i += 2)
                sum += (frame[i] << 8) + (i + 1 < end ? frame[i + 1] : 0);
            while (sum > 65535) sum = (sum & 65535) + (sum >> 16);
            return (~sum) & 65535;
        }
    }
}
