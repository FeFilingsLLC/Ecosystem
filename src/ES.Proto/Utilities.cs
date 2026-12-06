using Fe.Proto.TimeKeeping;
using System;
using System.Collections.Generic;
using System.Text;

namespace ES.Proto
{
    public static class Utilities
    {
        public static TimeStamp Now()
        {
            return new TimeStamp() { Unixtime = (ulong)DateTime.UtcNow.Ticks };
        }

        /// <summary>
        /// A timestamp for a stated moment. The field is named Unixtime and holds .NET
        /// ticks — that is what Now() writes and what every reader in this estate expects,
        /// so anything comparing a timestamp against a clock must use ticks too.
        /// </summary>
        public static TimeStamp At(DateTime whenUtc)
        {
            return new TimeStamp() { Unixtime = (ulong)whenUtc.Ticks };
        }
    }
}
