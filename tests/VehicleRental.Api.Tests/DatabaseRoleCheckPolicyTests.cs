using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Options;
using VehicleRental.Api.Http;
using VehicleRental.Infrastructure.Tenancy;

namespace VehicleRental.Api.Tests;

/// <summary>
/// Which role check mode is in force, by environment and setting. Production-safe by default: only Development may run
/// without enforcement unless an operator declares a short, dated emergency Warn, and nothing outside Development may
/// switch it off. The emergency Warn cannot quietly become permanent: it needs an end, at most 7 days ahead, and after
/// that end the readiness check fails and the API refuses to start.
/// </summary>
public class DatabaseRoleCheckPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private static IHostEnvironment In(string name) => new HostingEnvironment { EnvironmentName = name };

    private static TenancyOptions Options(DatabaseRoleCheckMode? mode, DateTimeOffset? warnUntil = null) =>
        new() { DatabaseRoleCheck = mode, DatabaseRoleCheckWarnUntil = warnUntil };

    [Theory]
    [InlineData(null, "Development", DatabaseRoleCheckMode.Warn)]
    [InlineData(null, "Production", DatabaseRoleCheckMode.Enforce)]
    [InlineData(null, "Staging", DatabaseRoleCheckMode.Enforce)]
    [InlineData(null, "Testing", DatabaseRoleCheckMode.Enforce)]
    [InlineData(null, "development", DatabaseRoleCheckMode.Warn)] // environment names are case-insensitive
    [InlineData(DatabaseRoleCheckMode.Enforce, "Development", DatabaseRoleCheckMode.Enforce)]
    [InlineData(DatabaseRoleCheckMode.Enforce, "Production", DatabaseRoleCheckMode.Enforce)]
    [InlineData(DatabaseRoleCheckMode.Warn, "Development", DatabaseRoleCheckMode.Warn)]
    [InlineData(DatabaseRoleCheckMode.Off, "Development", DatabaseRoleCheckMode.Off)]
    public void The_mode_in_force(DatabaseRoleCheckMode? configured, string environment, DatabaseRoleCheckMode expected)
    {
        DatabaseRoleCheckDecision decision = DatabaseRoleCheckPolicy.Resolve(Options(configured), In(environment), Now);

        Assert.Equal(expected, decision.Mode);
        Assert.Null(decision.EmergencyWarnUntil); // none of these is an emergency exception
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("Testing")]
    public void Off_is_refused_outside_Development(string environment)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            DatabaseRoleCheckPolicy.Resolve(Options(DatabaseRoleCheckMode.Off), In(environment), Now));

        Assert.Contains($"not in '{environment}'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Warn_outside_Development_without_an_end_is_refused()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            DatabaseRoleCheckPolicy.Resolve(Options(DatabaseRoleCheckMode.Warn), In("Production"), Now));

        Assert.Contains("must set Tenancy:DatabaseRoleCheckWarnUntil", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]        // ends now
    [InlineData(-60)]      // ended an hour ago
    public void Warn_outside_Development_whose_end_has_passed_is_refused(int minutesFromNow)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            DatabaseRoleCheckPolicy.Resolve(Options(DatabaseRoleCheckMode.Warn, Now.AddMinutes(minutesFromNow)), In("Production"), Now));

        Assert.Contains("ended at", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Warn_outside_Development_lasting_more_than_seven_days_is_refused()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            DatabaseRoleCheckPolicy.Resolve(Options(DatabaseRoleCheckMode.Warn, Now.AddDays(7).AddMinutes(1)), In("Production"), Now));

        Assert.Contains("more than 7 days ahead", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7 * 24 * 60)] // exactly the maximum
    public void A_dated_emergency_Warn_outside_Development_is_accepted_and_reported_as_such(int minutesFromNow)
    {
        DatabaseRoleCheckDecision decision =
            DatabaseRoleCheckPolicy.Resolve(Options(DatabaseRoleCheckMode.Warn, Now.AddMinutes(minutesFromNow)), In("Production"), Now);

        Assert.Equal(DatabaseRoleCheckMode.Warn, decision.Mode);
        Assert.Equal(Now.AddMinutes(minutesFromNow), decision.EmergencyWarnUntil);
    }

    [Fact]
    public void The_end_is_an_absolute_instant_whatever_offset_it_is_written_in()
    {
        // 2026-11-29 12:00 UTC is 23:00 in Melbourne in summer (+11:00). An end written as 23:30+11:00 is 30 minutes ahead,
        // not 11 hours ahead: the 7-day limit and the expiry compare instants, never local clock readings.
        var until = new DateTimeOffset(2026, 11, 29, 23, 30, 0, TimeSpan.FromHours(11));

        DatabaseRoleCheckDecision decision = DatabaseRoleCheckPolicy.Resolve(Options(DatabaseRoleCheckMode.Warn, until), In("Production"), Now);

        Assert.Equal(Now.AddMinutes(30), decision.EmergencyWarnUntil);

        // 22:59:59+11:00 is 11:59:59 UTC, one second before now: already ended, although its local reading looks "later".
        Assert.Throws<InvalidOperationException>(() =>
            DatabaseRoleCheckPolicy.Resolve(Options(DatabaseRoleCheckMode.Warn, new DateTimeOffset(2026, 11, 29, 22, 59, 59, TimeSpan.FromHours(11))), In("Production"), Now));
    }

    [Fact]
    public async Task Readiness_turns_unhealthy_once_the_emergency_has_ended_without_touching_the_database()
    {
        var clock = new FixedTime(Now.AddHours(2));
        var options = Microsoft.Extensions.Options.Options.Create(Options(DatabaseRoleCheckMode.Warn, Now.AddHours(1)));

        // No scope factory: an ended emergency is decided before any database work.
        var check = new DatabaseRoleHealthCheck(null!, options, In("Production"), clock);

        HealthCheckResult result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("ended at", result.Description, StringComparison.Ordinal);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
