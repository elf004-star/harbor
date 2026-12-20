using System;
using System.Collections.Generic;

namespace Harbor
{
    // Windows ICS handles ordinary addresses. Harbor responds for usable
    // reservations and for temporary assignments when Windows offers a blocked address.
    internal sealed class Dhcp
    {
        const int Discover = 1, Offer = 2, Request = 3, Decline = 4, Ack = 5, Nak = 6, Release = 7;
        const int LeaseSeconds = 3600;
        const uint Cookie = 0x63825363;
        readonly FixedAddresses addresses;
        readonly ObservedClients observed;
        AddressPool Pool { get { return addresses.Pool; } }
        LeaseBook Book { get { return addresses.Leases; } }
        public object SyncRoot { get { return addresses; } }

        public Dhcp(AddressPool pool, LeaseBook book, Dictionary<long, uint> assignments, ObservedClients observed = null)
            : this(new FixedAddresses(book) { Pool = pool }, observed)
        {
            foreach (var pair in assignments) addresses.Reserve(pair.Key, pair.Value);
        }

        public Dhcp(FixedAddresses addresses, ObservedClients observed)
        {
            this.addresses = addresses;
            this.observed = observed;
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
            public uint Current, Requested, Server, LeaseTime = LeaseSeconds;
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
                if (Mac(frame, 6) != Mac(Pool.Hardware, 0) || AddressPool.Read(frame, 26) != Pool.Gateway) return null;
            }
            else
            {
                uint destination = AddressPool.Read(frame, 30);
                if (Mac(frame, 6) != key || (destination != uint.MaxValue && destination != Pool.Gateway &&
                    destination != Pool.Broadcast)) return null;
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
                if (code == 51 && size == 4) message.LeaseTime = AddressPool.Read(frame, index);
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

        // If Windows happens to offer a reserved address to another device,
        // withhold that offer and service this client's retry from the free pool.
        bool CheckWindowsLease(Message message, byte[] frame)
        {
            if (message.Type != Offer && message.Type != Ack) return false;
            uint address = AddressPool.Read(frame, message.Start + 16);
            long key = message.Key;
            if (!Pool.Usable(address)) return false;
            bool renewal = message.Type == Ack && message.Current == address && Pool.Matches(address, key);
            if (renewal || addresses.Check(key, address) == AddressIssue.None)
            {
                Book.Hold(key, address, message.Type == Offer, message.Type == Offer ? 60 : message.LeaseTime);
                return false;
            }
            if (addresses.Check(key, addresses.ReservedFor(key)) == AddressIssue.None ||
                addresses.Check(key, Book.TemporaryFor(key)) == AddressIssue.None) return true;
            for (uint candidate = Pool.Broadcast - 1; candidate > Pool.Network; candidate--)
            {
                if (addresses.Check(key, candidate) != AddressIssue.None) continue;
                Book.Hold(key, candidate, true, 60, temporary: true);
                break;
            }
            return true;
        }

        // A true result consumes the frame. Only direct DHCP client messages can
        // produce a local response, and it always uses the hotspot's own gateway.
        public bool Handle(byte[] frame, bool outbound, out byte[] response)
        {
            lock (SyncRoot) return HandleLocked(frame, outbound, out response);
        }

        bool HandleLocked(byte[] frame, bool outbound, out byte[] response)
        {
            response = null;
            if (Pool == null) return false;
            Message message = Parse(frame, outbound);
            if (message == null || (message.Server != 0 && message.Server != Pool.Gateway)) return false;
            if (outbound) return CheckWindowsLease(message, frame);
            long key = message.Key;
            if (message.Type == Decline || message.Type == Release)
            {
                bool conflict = message.Type == Decline;
                Book.End(key, conflict ? message.Requested : message.Current, conflict);
                return false;
            }
            if (message.Type != Discover && message.Type != Request) return false;
            uint requested = message.Requested == 0 ? message.Current : message.Requested;
            uint target = addresses.ReservedFor(key);
            bool confirmedRenewal = message.Type == Request && message.Current != 0 && message.Current == requested &&
                Pool.Matches(requested, key);
            bool localRenewal = confirmedRenewal && requested == target && Book.LocalLease(key, requested);
            bool temporary = !localRenewal && addresses.Check(key, target) != AddressIssue.None;
            if (temporary) target = Book.TemporaryFor(key);
            if (confirmedRenewal && requested != target) return false;
            if (!localRenewal && addresses.Check(key, target) != AddressIssue.None) return false;
            int kind = message.Type == Discover ? Offer : requested == target ? Ack : Nak;
            if (kind != Nak)
            {
                Book.Hold(key, target, kind == Offer, kind == Ack ? LeaseSeconds : 60u, temporary, local: true);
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
            Option(options, 54, Pool.Gateway);
            if (msg.ClientId != null)
            {
                options.Add(61);
                options.Add((byte)msg.ClientId.Length);
                options.AddRange(msg.ClientId);
            }
            if (kind != Nak)
            {
                Option(options, 51, LeaseSeconds);
                Option(options, 1, Pool.Mask);
                Option(options, 3, Pool.Gateway);
                Option(options, 6, Pool.Gateway);
                Option(options, 28, Pool.Broadcast);
            }
            options.Add(255);

            const int start = 42;
            int length = start + Math.Max(300, 240 + options.Count);
            var frame = new byte[length];
            bool broadcast = kind == Nak || (msg.Current == 0 && (request[msg.Start+10] & 128) != 0);
            if (broadcast)
                for (int i = 0; i < 6; i++) frame[i] = 255;
            else Array.Copy(request, 6, frame, 0, 6);
            Array.Copy(Pool.Hardware, 0, frame, 6, 6);
            Write16(frame, 12, 0x0800);
            frame[14] = 0x45;
            Write16(frame, 16, length - 14);
            frame[22] = 64;
            frame[23] = 17;
            Write32(frame, 26, Pool.Gateway);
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
