using Jaffar_Mall_Rent_Management_System.Models;

namespace Jaffar_Mall_Rent_Management_System.Utilities
{
    public sealed class RentCalculationResult
    {
        public decimal InitialMonthlyRent { get; init; }
        public decimal IntervalRent { get; init; }
        public decimal TotalExpected { get; init; }
        public decimal TotalPaid { get; init; }
        public decimal CurrentPaidRent { get; init; }
        public decimal Balance { get; init; }
        public int IntervalsPaid { get; init; }
        public decimal UnpaidIntervalRent { get; init; }
        public DateTime EarliestUnpaidDueDate { get; init; }
        public DateTime NextRentDueDate { get; init; }
        public bool IsFullyPaidForLeaseDuration { get; init; }
        public string Status { get; init; } = "Paid";
    }

    /// <summary>
    /// Single source of truth for all lease rent, billing cycle, partial final cycle,
    /// and compound increment calculations across the application.
    /// </summary>
    public static class RentCalculator
    {
        /// <summary>
        /// Back-calculates the original monthly rent at lease start if automated
        /// increments have already increased lease.RentAmount.
        /// </summary>
        public static decimal GetInitialMonthlyRent(PropertyLease lease)
        {
            var startDate = lease.StartDate ?? lease.CreatedAt;
            decimal initialRent = lease.RentAmount;

            if (initialRent > 0 &&
                lease.IncrementMonths > 0 &&
                lease.IncrementPercentage > 0 &&
                lease.LastIncrementDate.HasValue)
            {
                int monthsSinceStart =
                    (lease.LastIncrementDate.Value.Year - startDate.Year) * 12 +
                    (lease.LastIncrementDate.Value.Month - startDate.Month);

                if (lease.LastIncrementDate.Value.Day < startDate.Day)
                {
                    monthsSinceStart--;
                }

                int incrementsApplied = Math.Max(0, monthsSinceStart / lease.IncrementMonths);
                for (int inc = 0; inc < incrementsApplied; inc++)
                {
                    initialRent /= (1m + lease.IncrementPercentage / 100m);
                }

                initialRent = Math.Round(initialRent, 2);
            }

            return initialRent;
        }

        /// <summary>
        /// Returns the monthly rent for a 0-based month index, applying compound increments.
        /// </summary>
        public static decimal GetMonthlyRent(
            decimal initialRent,
            int monthIndex,
            int incrementMonths,
            decimal incrementPercentage)
        {
            if (initialRent <= 0) return 0;

            int increments = (incrementMonths > 0 && incrementPercentage > 0)
                ? monthIndex / incrementMonths
                : 0;

            decimal monthRent = initialRent;
            for (int inc = 0; inc < increments; inc++)
            {
                monthRent += monthRent * (incrementPercentage / 100m);
            }

            return monthRent;
        }

        /// <summary>
        /// Computes the expected rent for a 0-based billing interval index,
        /// capping the final cycle to lease.Months if not evenly divisible.
        /// </summary>
        public static decimal GetIntervalRent(
            PropertyLease lease,
            decimal initialRent,
            int intervalIndex,
            out int monthsInInterval)
        {
            int rentDueMonths = lease.RentDueMonths > 0 ? lease.RentDueMonths : 1;
            int totalLeaseMonths = lease.Months > 0 ? lease.Months : int.MaxValue;
            int intervalStartMonth = intervalIndex * rentDueMonths;

            if (intervalStartMonth >= totalLeaseMonths)
            {
                monthsInInterval = 0;
                return 0;
            }

            monthsInInterval = Math.Min(rentDueMonths, totalLeaseMonths - intervalStartMonth);
            decimal total = 0;

            for (int m = 0; m < monthsInInterval; m++)
            {
                total += GetMonthlyRent(
                    initialRent,
                    intervalStartMonth + m,
                    lease.IncrementMonths,
                    lease.IncrementPercentage);
            }

            return total;
        }

        /// <summary>
        /// Calculates the complete rent status snapshot for a lease as of the given date.
        /// </summary>
        public static RentCalculationResult CalculateSummary(
            PropertyLease lease,
            decimal totalPaid,
            DateTime today)
        {
            var startDate = lease.StartDate ?? lease.CreatedAt;
            var todayDate = today.Date;
            int rentDueMonths = lease.RentDueMonths > 0 ? lease.RentDueMonths : 1;
            int totalLeaseMonths = lease.Months > 0 ? lease.Months : int.MaxValue;
            decimal initialRent = GetInitialMonthlyRent(lease);

            // 1. Expected rent up to today (upfront billing per started cycle)
            int expectedIntervals = 0;
            decimal totalExpected = 0;
            decimal currentIntervalRent = 0;

            while (true)
            {
                decimal cycleRent = GetIntervalRent(lease, initialRent, expectedIntervals, out int monthsInInterval);
                if (monthsInInterval == 0) break;

                currentIntervalRent = cycleRent;
                expectedIntervals++;
                totalExpected += cycleRent;

                int coveredMonths = (expectedIntervals - 1) * rentDueMonths + monthsInInterval;
                var candidateDate = startDate.AddMonths(coveredMonths);

                if (coveredMonths >= totalLeaseMonths ||
                    candidateDate > todayDate ||
                    (lease.EndDate.HasValue && candidateDate > lease.EndDate.Value))
                {
                    break;
                }
            }

            // 2. Paid intervals & next unpaid interval rent
            int intervalsPaid = 0;
            decimal accumulatedExpected = 0;
            decimal unpaidIntervalRent = 0;

            if (initialRent > 0)
            {
                while (true)
                {
                    decimal cycleRent = GetIntervalRent(lease, initialRent, intervalsPaid, out int monthsInInterval);
                    if (monthsInInterval == 0 || cycleRent == 0) break;

                    if (totalPaid >= accumulatedExpected + cycleRent - 0.01m)
                    {
                        accumulatedExpected += cycleRent;
                        intervalsPaid++;
                    }
                    else
                    {
                        unpaidIntervalRent = cycleRent;
                        break;
                    }
                }
            }

            bool isFullyPaidForLeaseDuration = lease.Months > 0 && intervalsPaid * rentDueMonths >= lease.Months;

            // 3. Balance & due dates
            decimal previousExpected = totalExpected - currentIntervalRent;
            decimal currentPaidRent = Math.Max(0, totalPaid - previousExpected);
            decimal balance = totalExpected - totalPaid;

            int nextDueOffsetMonths = lease.Months > 0
                ? Math.Min(rentDueMonths * (intervalsPaid + 1), lease.Months)
                : rentDueMonths * (intervalsPaid + 1);
            var earliestUnpaidDueDate = startDate.AddMonths(nextDueOffsetMonths);
            if (lease.EndDate.HasValue && earliestUnpaidDueDate > lease.EndDate.Value)
            {
                earliestUnpaidDueDate = lease.EndDate.Value;
            }

            var nextRentDueDate = startDate.AddMonths(lease.Months > 0 ? Math.Min(rentDueMonths, lease.Months) : rentDueMonths);
            int step = 2;
            while (nextRentDueDate < todayDate)
            {
                int nextOffset = lease.Months > 0 ? Math.Min(rentDueMonths * step, lease.Months) : rentDueMonths * step;
                var nextCandidate = startDate.AddMonths(nextOffset);
                if (nextCandidate <= nextRentDueDate) break;
                if (lease.EndDate.HasValue && nextCandidate > lease.EndDate.Value) break;
                nextRentDueDate = nextCandidate;
                step++;
            }

            // 4. Status
            string status = "Paid";
            if (balance < 0)
            {
                status = "Overpaid";
            }
            else if (balance > 0)
            {
                status = earliestUnpaidDueDate.Date < todayDate ? "Overdue" : "Pending";
            }

            return new RentCalculationResult
            {
                InitialMonthlyRent = initialRent,
                IntervalRent = currentIntervalRent,
                TotalExpected = totalExpected,
                TotalPaid = totalPaid,
                CurrentPaidRent = currentPaidRent,
                Balance = balance,
                IntervalsPaid = intervalsPaid,
                UnpaidIntervalRent = unpaidIntervalRent,
                EarliestUnpaidDueDate = earliestUnpaidDueDate,
                NextRentDueDate = nextRentDueDate,
                IsFullyPaidForLeaseDuration = isFullyPaidForLeaseDuration,
                Status = status
            };
        }
    }
}
