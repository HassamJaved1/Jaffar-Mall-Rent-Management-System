using Jaffar_Mall_Rent_Management_System.Models;
using Jaffar_Mall_Rent_Management_System.Repositories;

namespace Jaffar_Mall_Rent_Management_System.Services
{
    /// <summary>
    /// Background service that runs once per day and sends automated rent reminders:
    /// - 7-day advance notice  → sends to Tenant + Manager
    /// - On due date (no payment) → sends urgent notice to Tenant + Manager
    /// </summary>
    public class RentReminderService : BackgroundService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<RentReminderService> _logger;

        // How often to check (every 24 hours)
        private readonly TimeSpan _checkInterval = TimeSpan.FromDays(10);

        public RentReminderService(IServiceScopeFactory scopeFactory, ILogger<RentReminderService> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("[RentReminder] Service started. Will check every 24 hours.");

            // Run once immediately on startup, then every 24h
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ProcessRemindersAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[RentReminder] Unexpected error during processing.");
                }

                await Task.Delay(_checkInterval, stoppingToken);
            }
        }

        private async Task ProcessRemindersAsync()
        {
            _logger.LogInformation("[RentReminder] Running daily check at {Time}", DateTime.Now);

            using var scope = _scopeFactory.CreateScope();
            var leasesRepo   = scope.ServiceProvider.GetRequiredService<LeasesRepository>();
            var tenantRepo   = scope.ServiceProvider.GetRequiredService<TenantRepository>();
            var propertyRepo = scope.ServiceProvider.GetRequiredService<PropertyRepository>();
            var rentRepo     = scope.ServiceProvider.GetRequiredService<RentRepository>();
            var emailService = scope.ServiceProvider.GetRequiredService<EmailService>();
            var config       = scope.ServiceProvider.GetRequiredService<IConfiguration>();

            string managerEmail = config["EmailSettings:ManagerEmail"] ?? config["EmailSettings:SmtpUser"] ?? "";

            var today = DateTime.Today;
            var allLeases = await leasesRepo.GetAllLeasesAsync();
            var activeLeases = allLeases.Where(l => l.Status == LeaseStatus.Active).ToList();

            _logger.LogInformation("[RentReminder] Found {Count} active leases to check.", activeLeases.Count);

            foreach (var lease in activeLeases)
            {
                try
                {
                    var tenant   = await tenantRepo.GetTenantByIdAsync(lease.TenantId);
                    var property = await propertyRepo.GetPropertyByIdAsync(lease.PropertyId);

                    if (tenant == null || property == null || string.IsNullOrEmpty(tenant.Email))
                        continue;

                    var nextDueDate = CalculateNextDueDate(lease, today);
                    if (nextDueDate == null) continue;

                    var dueDate = nextDueDate.Value;

                    // Calculate total paid for this period
                    decimal totalPaid = await rentRepo.GetTotalPaidByLeaseIdAsync(lease.Id);

                    // Check if lease has ended and make property vacant automatically
                    if (lease.EndDate.HasValue && today.Date > lease.EndDate.Value.Date)
                    {
                        if (property.Status != (byte)PropertyStatus.Vacant || !string.IsNullOrEmpty(property.TenantName))
                        {
                            property.Status = (byte)PropertyStatus.Vacant;
                            property.TenantName = null;
                            await propertyRepo.UpdatePropertyAsync(property);
                            _logger.LogInformation("[RentReminder] Lease {LeaseId} expired. Property {PropertyId} automatically set to Vacant.", lease.Id, property.Id);
                        }
                    }

                    // How many full payment periods have elapsed?
                    var startDate  = lease.StartDate ?? lease.CreatedAt;
                    int rentDueMonths = lease.RentDueMonths > 0 ? lease.RentDueMonths : 1;
                    decimal initialRent = lease.RentAmount;
                    int intervalsPaid = 0;
                    decimal intervalRent = 0;

                    if (initialRent > 0)
                    {
                        // 1. Back-calculate the initial rent at the start of the lease
                        if (lease.IncrementMonths > 0 && lease.IncrementPercentage > 0 && lease.LastIncrementDate.HasValue)
                        {
                            int monthsSinceStart = (lease.LastIncrementDate.Value.Year - startDate.Year) * 12 + lease.LastIncrementDate.Value.Month - startDate.Month;
                            if (lease.LastIncrementDate.Value.Day < startDate.Day)
                            {
                                monthsSinceStart--;
                            }
                            
                            int incrementsApplied = monthsSinceStart / lease.IncrementMonths;
                            
                            for (int inc = 0; inc < incrementsApplied; inc++)
                            {
                                initialRent = initialRent / (1m + lease.IncrementPercentage / 100m);
                            }
                            
                            initialRent = Math.Round(initialRent, 2);
                        }

                        // 2. Iteratively calculate expected rent for each interval (capping partial final cycle)
                        int totalLeaseMonths = lease.Months > 0 ? lease.Months : int.MaxValue;
                        decimal accumulatedExpectedRent = 0;

                        while (true)
                        {
                            int intervalStartMonth = intervalsPaid * rentDueMonths;
                            if (intervalStartMonth >= totalLeaseMonths)
                                break;

                            int monthsInThisInterval = Math.Min(rentDueMonths, totalLeaseMonths - intervalStartMonth);
                            decimal currentIntervalRent = 0;
                            // Calculate rent for all months inside this interval
                            for (int m = 0; m < monthsInThisInterval; m++)
                            {
                                int monthIndex = intervalStartMonth + m;
                                int increments = 0;
                                if (lease.IncrementMonths > 0 && lease.IncrementPercentage > 0)
                                {
                                    increments = monthIndex / lease.IncrementMonths;
                                }
                                
                                decimal monthRent = initialRent;
                                for (int inc = 0; inc < increments; inc++)
                                {
                                    monthRent += monthRent * (lease.IncrementPercentage / 100m);
                                }
                                
                                currentIntervalRent += monthRent;
                            }

                            if (currentIntervalRent == 0) break; // Failsafe

                            // Check if total payments cover this interval fully
                            if (totalPaid >= accumulatedExpectedRent + currentIntervalRent - 0.01m)
                            {
                                accumulatedExpectedRent += currentIntervalRent;
                                intervalsPaid++;
                            }
                            else
                            {
                                intervalRent = currentIntervalRent; // This is the rent due for the currently unpaid interval
                                break;
                            }
                        }
                    }
                    else
                    {
                        continue; // If rent is 0, nothing to do
                    }

                    if (lease.Months > 0 && intervalsPaid * rentDueMonths >= lease.Months)
                        continue; // Fully paid up to lease duration

                    int unpaidEndOffset = lease.Months > 0
                        ? Math.Min(rentDueMonths * (intervalsPaid + 1), lease.Months)
                        : rentDueMonths * (intervalsPaid + 1);
                    var earliestUnpaidDate = startDate.AddMonths(unpaidEndOffset);

                    if (lease.EndDate.HasValue && earliestUnpaidDate > lease.EndDate.Value)
                        earliestUnpaidDate = lease.EndDate.Value;

                    // Use .Date to ignore time components for logic comparison
                    DateTime todayDate = today.Date;
                    DateTime unpaidDate = earliestUnpaidDate.Date;
                    int daysUntilDue = (unpaidDate - todayDate).Days;

                    // ── Period Opening Reminder (First 5 days of collection period) ────────
                    var periodStartDate = unpaidDate.AddMonths(-rentDueMonths).Date;
                    int daysSincePeriodStarted = (todayDate - periodStartDate).Days;

                    // 1. Initial Period Reminder (Window: Day 0 to Day 4 of the period)
                    if (daysSincePeriodStarted >= 0 && daysSincePeriodStarted < 5)
                    {
                        _logger.LogInformation("[RentReminder] Sending initial period reminder (Day {Day}) → {Tenant} ({Property})", daysSincePeriodStarted, tenant.Name, property.Name);
                        //await emailService.SendPendingRentReminderEmailAsync(
                        //    tenant.Email, tenant.Name, property.Name,
                        //    intervalRent, unpaidDate, managerEmail);
                    }
                    // 2. 7-day advance reminder
                    else if (daysUntilDue == 7)
                    {
                        _logger.LogInformation("[RentReminder] Sending 7-day reminder → {Tenant} ({Property})", tenant.Name, property.Name);
                        await emailService.SendRentReminderEmailAsync(
                            tenant.Email, tenant.Name, property.Name,
                            intervalRent, unpaidDate, managerEmail);
                    }
                    // 3. Due today not paid (Becomes Pending/Overdue)
                    else if (daysUntilDue == 0)
                    {
                        _logger.LogInformation("[RentReminder] Sending overdue notice → {Tenant} ({Property})", tenant.Name, property.Name);
                        await emailService.SendRentOverdueEmailAsync(
                            tenant.Email, tenant.Name, property.Name,
                            intervalRent, unpaidDate, managerEmail);
                    }
                    // 4. Overdue / Persistent Reminders
                    // Send immediately when the rent first becomes overdue (-1 day),
                    // then continue every 3 days as a reminder.
                    else if (daysUntilDue < 0 && (daysUntilDue == -1 || Math.Abs(daysUntilDue) % 3 == 0))
                    {
                        _logger.LogInformation("[RentReminder] Sending ongoing pending/overdue reminder → {Tenant} ({Property})", tenant.Name, property.Name);
                        await emailService.SendRentOverdueEmailAsync(
                            tenant.Email, tenant.Name, property.Name,
                            intervalRent, unpaidDate, managerEmail);
                    }

                    // ── Automated Rent Increment ───────────────────────
                    if (lease.IncrementMonths > 0 && lease.IncrementPercentage > 0 && (!lease.EndDate.HasValue || today <= lease.EndDate.Value))
                    {
                        var baseDate = lease.LastIncrementDate ?? lease.StartDate ?? lease.CreatedAt;
                        var nextIncrementDue = baseDate.AddMonths(lease.IncrementMonths);

                        if (today.Date == nextIncrementDue.Date)
                        {
                            decimal oldRent = lease.RentAmount;
                            decimal increaseAmount = oldRent * (lease.IncrementPercentage / 100);
                            decimal newRent = oldRent + increaseAmount;

                            _logger.LogInformation("[RentIncrement] Incrementing rent for Lease {Id} ({Tenant} - {Property}). From {Old} to {New} (+{Percent}%)", 
                                lease.Id, tenant.Name, property.Name, oldRent.ToString("N2"), newRent.ToString("N2"), lease.IncrementPercentage);

                            lease.RentAmount = newRent;
                            lease.LastIncrementDate = nextIncrementDue; // Advance strictly by the increment interval
                            lease.UpdatedAt = DateTime.UtcNow;

                            bool success = await leasesRepo.UpdateLeaseAsync(lease);
                            if (success)
                            {
                                // Optional: Notify tenant/manager about rent increase
                                try {
                                    await emailService.SendRentIncreaseNotificationAsync(
                                        tenant.Email, tenant.Name, property.Name, 
                                        oldRent, newRent, lease.IncrementPercentage, today);
                                } catch (Exception ex) {
                                    _logger.LogWarning("[RentIncrement] Failed to send notification email: {Msg}", ex.Message);
                                }
                            }
                            else
                            {
                                _logger.LogError("[RentIncrement] Failed to update Lease {Id} with new rent.", lease.Id);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[RentReminder] Error processing lease {LeaseId}", lease.Id);
                }
            }

            _logger.LogInformation("[RentReminder] Daily check complete.");
        }

        /// <summary>
        /// Calculates the next rent due date based on the lease start date and interval.
        /// Returns the next date that falls on or after today.
        /// </summary>
        private static DateTime? CalculateNextDueDate(PropertyLease lease, DateTime today)
        {
            var startDate = lease.StartDate ?? lease.CreatedAt;
            int rentDueMonths = lease.RentDueMonths > 0 ? lease.RentDueMonths : 1;

            var candidate = startDate.AddMonths(rentDueMonths);

            if (startDate > today) return candidate; // Lease hasn't started yet

            // Find the next due date after or on today
            while (candidate < today)
            {
                 var nextCandidate = candidate.AddMonths(rentDueMonths);
                 if (lease.EndDate.HasValue && nextCandidate > lease.EndDate.Value)
                     break;
                 candidate = nextCandidate;
            }

            // Respect lease end date
            if (lease.EndDate.HasValue && candidate > lease.EndDate.Value)
                return null;

            return candidate;
        }
    }
}
