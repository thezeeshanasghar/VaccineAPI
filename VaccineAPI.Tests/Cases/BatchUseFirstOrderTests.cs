using System;
using System.Collections.Generic;
using System.Linq;
using VaccineAPI.Models;
using VaccineAPI.Services;
using Xunit;

namespace VaccineAPI.Tests.Cases
{
    /// <summary>Draw order (BATCH_USE_FIRST_SPEC §2): expiry → Use first → smaller lot → older; a lot's rows stay together.</summary>
    public class BatchUseFirstOrderTests
    {
        static readonly DateTime Jan = new DateTime(2029, 1, 31);
        static Stock S(int id, string lot, DateTime? exp, int qty, bool pin = false) =>
            new Stock { Id = id, BatchLot = lot, Expiry = exp, Quantity = qty, UseFirst = pin };

        // The NIMENRIX case: NJ5270 on two bills (185 + 20), NT5896 40, NA9798 20, PA0366 later.
        static List<Stock> Nimenrix(bool pinNj) => new List<Stock>
        {
            S(1, "NJ5270/KC9714", Jan, 185, pinNj), S(2, "NT5896/KC9714", Jan, 40),
            S(3, "NJ5270/KC9714", Jan, 20, pinNj), S(4, "NA9798/KC9713", Jan, 20),
            S(5, "PA0366/MF1728", new DateTime(2029, 12, 31), 25), S(6, "PA0366/MF1728", new DateTime(2029, 12, 31), 100),
        };

        [Fact]
        public void SameExpiry_SmallerLotFirst_LotRowsTogether()
        {
            var ids = InventoryTransactionService.OrderForUse(Nimenrix(false)).Select(s => s.Id).ToList();
            Assert.Equal(new[] { 4, 2, 1, 3, 5, 6 }, ids);
        }

        [Fact]
        public void PinnedLot_BeatsSameExpiry()
        {
            var ids = InventoryTransactionService.OrderForUse(Nimenrix(true)).Select(s => s.Id).ToList();
            Assert.Equal(new[] { 1, 3, 4, 2, 5, 6 }, ids);
        }

        [Fact]
        public void Pin_NeverBeatsEarlierExpiry()
        {
            var rows = new List<Stock> { S(1, "LATE", new DateTime(2030, 1, 1), 5, pin: true), S(2, "EARLY", Jan, 500) };
            Assert.Equal("EARLY", InventoryTransactionService.OrderForUse(rows).First().BatchLot);
        }

        [Fact]
        public void SameDay_DifferentTimes_AreATie()
        {
            var rows = new List<Stock> { S(1, "BIG", Jan.AddHours(0), 90), S(2, "SMALL", Jan.AddHours(5), 10) };
            Assert.Equal("SMALL", InventoryTransactionService.OrderForUse(rows).First().BatchLot);
        }

        [Fact]
        public void Undated_Last()
        {
            var rows = new List<Stock> { S(1, "NODATE", null, 1), S(2, "DATED", Jan, 900) };
            Assert.Equal("DATED", InventoryTransactionService.OrderForUse(rows).First().BatchLot);
        }
    }
}
