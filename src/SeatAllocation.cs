using System;
using System.Collections.Generic;
using System.Linq;

namespace Harbor
{
    internal sealed class SeatAllocation
    {
        public readonly int Effective;
        public readonly HashSet<long> Granted;
        public readonly long[] Waiting;

        SeatAllocation(int effective, long[] ordered)
        {
            Effective = effective;
            Granted = new HashSet<long>(ordered.Take(effective));
            Waiting = ordered.Skip(effective).ToArray();
        }

        public static SeatAllocation Calculate(IEnumerable<Device> devices, int setting, int capacity)
        {
            int effective = setting == 0 ? capacity : Math.Min(setting, capacity);
            var ordered = devices.Where(d => d.Online && d.Limit != 0)
                .OrderByDescending(d => d.Priority).ThenBy(d => d.Arrival)
                .ThenBy(d => d.Key).Select(d => d.Key).ToArray();
            return new SeatAllocation(effective, ordered);
        }
    }
}
