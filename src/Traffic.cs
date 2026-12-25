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
        struct Frame
        {
            public byte[] Data;
            public int Length;
            public bool Down;
        }

        public readonly Meter Meter;
        public readonly int Kbps;
        readonly Queue<Frame> frames = new Queue<Frame>();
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

        // A frame larger than the bucket goes out once the bucket is full. The
        // resulting debt delays later frames, so the average rate still holds.
        double Required(int length)
        {
            return Math.Min(length, burst);
        }

        bool HasSpace(int length)
        {
            return Kbps > 0 && queued + length <= Math.Min(2097152, Math.Max(6144, bytesPerSecond * 0.25));
        }

        void SendAndMeter(bool down, int length, Action send)
        {
            send();
            Meter.Add(down, length);
        }

        public void Submit(long now, bool down, int length, Action send, Func<byte[]> copy)
        {
            if (Kbps < 0)
            {
                SendAndMeter(down, length, send);
                return;
            }
            if (Kbps == 0) return;
            if (frames.Count == 0)
            {
                Refill(now);
                if (credit >= Required(length))
                {
                    SendAndMeter(down, length, send);
                    credit -= length;
                    return;
                }
            }
            if (!HasSpace(length)) return;
            frames.Enqueue(new Frame { Data = copy(), Length = length, Down = down });
            queued += length;
        }

        public int Release(long now, Action<byte[], int, bool> send)
        {
            while (frames.Count > 0)
            {
                Refill(now);
                Frame frame = frames.Peek();
                if (credit < Required(frame.Length))
                    return (int)Math.Ceiling((Required(frame.Length) - credit) * 1000 / bytesPerSecond);
                frames.Dequeue();
                queued -= frame.Length;
                SendAndMeter(frame.Down, frame.Length, () => send(frame.Data, frame.Length, frame.Down));
                credit -= frame.Length;
            }
            return 100;
        }

        public void Observe(bool down, int length)
        {
            Meter.Add(down, length);
        }
    }

    internal sealed class Rules
    {
        public readonly Dictionary<long, Lane> Lanes;
        public readonly bool Control;
        public readonly Dhcp Reservations;
        public readonly ObservedClients Observed;

        readonly int newDeviceLimit;
        readonly Dictionary<long, int> offlineLimits;

        public Rules(Dictionary<long, Lane> lanes, Dhcp reservations, ObservedClients observed,
            int newDeviceLimit, Dictionary<long, int> offlineLimits)
        {
            Lanes = lanes;
            Reservations = reservations;
            Observed = observed;
            this.newDeviceLimit = newDeviceLimit;
            this.offlineLimits = offlineLimits;
            Control = reservations != null || newDeviceLimit >= 0 || offlineLimits.Values.Any(limit => limit >= 0)
                || lanes.Values.Any(lane => lane.Kbps >= 0);
        }

        // A joining client can send data before the next peer snapshot assigns a lane.
        public bool BlockUntilSync(long key)
        {
            if (!ObservedClients.Client(key)) return false;
            int limit;
            return (offlineLimits.TryGetValue(key, out limit) ? limit : newDeviceLimit) >= 0;
        }
    }
}
