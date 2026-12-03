using System;
using System.Globalization;
using System.Runtime.InteropServices;

namespace SharedMemoryTests
{
    /// <summary>
    /// A structure holding a DateTime and a decimal, which .NET Framework lays out unlike 64-bit .NET 10, so that the library
    /// copies it field by field there: for the rows that write it in one runtime and read it in another. Compiled into the tests
    /// and the peer.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Stamped
    {
        public int Id;
        public DateTime When;
        public decimal Amount;
        public int Check;

        /// <summary>
        /// <paramref name="count"/> structures, each field set from its Id, the first Id being <paramref name="first"/>.
        /// </summary>
        public static Stamped[] Series(int count, int first)
        {
            var items = new Stamped[count];
            for (int i = 0; i < count; i++)
            {
                int id = first + i;
                items[i] = new Stamped
                {
                    Id = id,
                    When = new DateTime(2026, 11, 22, 12, 0, 0, DateTimeKind.Utc).AddMinutes(id).AddTicks(id),
                    Amount = new decimal(1234567 + id, id, 0, id % 2 == 1, (byte)(id % 10)),
                    Check = ~id,
                };
            }
            return items;
        }

        /// <summary>
        /// Every field of every structure, as text that two processes can compare.
        /// </summary>
        public static string Describe(Stamped[] items)
        {
            var parts = new string[items.Length];
            for (int i = 0; i < items.Length; i++)
                parts[i] = items[i].ToString();
            return String.Join(";", parts);
        }

        public override string ToString()
        {
            return String.Format(CultureInfo.InvariantCulture, "{0}/{1}/{2}/{3}/{4}", Id, When.Ticks, When.Kind, Amount, Check);
        }
    }
}
