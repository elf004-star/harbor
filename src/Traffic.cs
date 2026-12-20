using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace Harbor
{
    internal sealed class Meter
    {
        public long Down, Up;
        public void Add(bool down, int bytes)
        {
            if (down) Interlocked.Add(ref Down, bytes);
            else Interlocked.Add(ref Up, bytes);
        }
    }

    // One FIFO for both directions. The bucket absorbs small bursts, then
    // releases frames at the configured aggregate rate, independently per MAC.
    internal sealed class Lane
    {
        public readonly Meter Meter;
        public readonly int Kbps;
        readonly Queue<byte[]> frames = new Queue<byte[]>();
        readonly double bytesPerSecond, burst;
        long last;
        double credit;
        int queued;

        public Lane(Meter meter, int kbps)
        {
            Meter = meter;
            Kbps = kbps;
            bytesPerSecond = kbps * 125.0;
            burst = Math.Max(1536, bytesPerSecond * 0.02);
            credit = burst;
        }

        void Refill(long now)
        {
            credit = Math.Min(burst, credit + (now - last) * bytesPerSecond / Stopwatch.Frequency);
            last = now;
        }

        public bool Admit(int length, long now)
        {
            if (Kbps < 0) return true;
            if (Kbps == 0 || frames.Count > 0) return false;
            Refill(now);
            if (credit < length) return false;
            credit -= length;
            return true;
        }

        public bool HasSpace(int length)
        {
            return Kbps > 0 && queued + length <= Math.Min(2097152, Math.Max(6144, bytesPerSecond * 0.25));
        }

        public void Enqueue(byte[] packet)
        {
            frames.Enqueue(packet);
            queued += packet.Length - PacketFilter.Header;
        }

        public int WaitMilliseconds(long now)
        {
            if (frames.Count == 0) return 100;
            Refill(now);
            int next = frames.Peek().Length - PacketFilter.Header;
            return Math.Max(0, (int)Math.Ceiling((next - credit) * 1000 / bytesPerSecond));
        }

        public byte[] Take()
        {
            byte[] packet = frames.Dequeue();
            int length = packet.Length - PacketFilter.Header;
            queued -= length;
            credit -= length;
            return packet;
        }
    }

    internal sealed class Rules
    {
        public readonly Dictionary<long, Lane> Lanes;
        public readonly bool Control;
        public readonly Dhcp Reservations;

        public Rules(Dictionary<long, Lane> lanes, Dhcp reservations = null)
        {
            Lanes = lanes;
            Reservations = reservations;
            Control = reservations != null || lanes.Values.Any(lane => lane.Kbps >= 0);
        }
    }

    internal static class Seats
    {
        public static HashSet<long> Select(IEnumerable<Device> devices, int count)
        {
            return new HashSet<long>(devices.Where(d => d.Online && d.Limit != 0)
                .OrderByDescending(d => d.Priority).ThenBy(d => d.Arrival)
                .ThenBy(d => d.Key).Take(count).Select(d => d.Key));
        }
    }
}
