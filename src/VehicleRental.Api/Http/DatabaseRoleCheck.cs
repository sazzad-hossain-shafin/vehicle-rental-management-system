using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using VehicleRental.Infrastructure.Tenancy;

namespace VehicleRental.Api.Http;

/// <summary>The role check mode in force and, for an emergency Warn outside Development, when that exception ends.</summary>
internal sealed record DatabaseRoleCheckDecision(DatabaseRoleCheckMode Mode, DateTimeOffset? EmergencyWarnUntil);

/// <summary>
/// Decides the role check mode in force. Production-safe by default: when <c>Tenancy:DatabaseRoleCheck</c> is not set,
/// Development uses Warn (local work with a privileged role keeps going) and every other environment uses Enforce, so a
/// deployment that forgets the setting cannot start as an unsafe role. Off is refused outside Development.
/// <para>
/// Warn outside Development is an EMERGENCY EXCEPTION, never a normal configuration: it must name its own end in
/// <c>Tenancy:DatabaseRoleCheckWarnUntil</c> (UTC, at most <see cref="MaximumEmergencyWarn"/> ahead). Without a valid end
/// the API refuses to start; while it lasts /health reports Degraded; once it has passed /health reports Unhealthy and the
/// next start is refused. So it cannot quietly become the permanent production setting.
/// </para>
/// </summary>
internal static class DatabaseRoleCheckPolicy
{
    public static readonly TimeSpan MaximumEmergencyWarn = TimeSpan.FromDays(7);

    public static DatabaseRoleCheckDecision Resolve(TenancyOptions options, IHostEnvironment environment, DateTimeOffset now)
    {
        bool development = environment.IsDevelopment();

        switch (options.DatabaseRoleCheck)
        {
            case null:
                return new(development ? DatabaseRoleCheckMode.Warn : DatabaseRoleCheckMode.Enforce, null);

            case DatabaseRoleCheckMode.Off when !development:
                throw new InvalidOperationException(
                    $"Tenancy:DatabaseRoleCheck=Off is allowed only in the Development environment, not in '{environment.EnvironmentName}'. " +
                    "Remove the setting (Enforce is the default) or, as a temporary emergency measure only, use Warn with " +
                    "Tenancy:DatabaseRoleCheckWarnUntil; see docs/multi-tenancy/runtime-role-runbook.md.");

            case DatabaseRoleCheckMode.Warn when !development:
                DateTimeOffset until = options.DatabaseRoleCheckWarnUntil
                    ?? throw new InvalidOperationException(
                        $"Tenancy:DatabaseRoleCheck=Warn outside Development ('{environment.EnvironmentName}') is an emergency exception and " +
                        "must set Tenancy:DatabaseRoleCheckWarnUntil (a UTC time at most 7 days ahead); see docs/multi-tenancy/runtime-role-runbook.md.");

                if (until <= now)
                {
                    throw new InvalidOperationException(
                        $"The emergency Tenancy:DatabaseRoleCheck=Warn ended at {until:u}. Fix the database role and remove the setting " +
                        "(Enforce is the default), or, if the emergency really continues, set a new end deliberately.");
                }

                if (until - now > MaximumEmergencyWarn)
                {
                    throw new InvalidOperationException(
                        $"Tenancy:DatabaseRoleCheckWarnUntil ({until:u}) is more than 7 days ahead. An emergency exception must be short; " +
                        "set an end within 7 days and renew it deliberately if needed.");
                }

                return new(DatabaseRoleCheckMode.Warn, until);

            default:
                return new(options.DatabaseRoleCheck.Value, null);
        }
    }
}

/// <summary>
/// At startup, checks that the database role the API connects as is safe (not a superuser, no BYPASSRLS, owns no tables,
/// cannot create objects, cannot change the migration history). What happens on a violation depends on the mode chosen by
/// <see cref="DatabaseRoleCheckPolicy"/>: Off does nothing, Warn logs it, Enforce refuses to start.
/// An unreachable database is not a violation here (the API already starts degraded in that case); the health check below
/// keeps checking and reports Unhealthy in Enforce mode until it can confirm the role is safe.
/// </summary>
internal sealed class DatabaseRoleStartupCheck : IHostedService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IOptions<TenancyOptions> _options;
    private readonly IHostEnvironment _environment;
    private readonly TimeProvider _time;
    private readonly ILogger<DatabaseRoleStartupCheck> _logger;

    public DatabaseRoleStartupCheck(
        IServiceScopeFactory scopes,
        IOptions<TenancyOptions> options,
        IHostEnvironment environment,
        TimeProvider time,
        ILogger<DatabaseRoleStartupCheck> logger)
    {
        _scopes = scopes;
        _options = options;
        _environment = environment;
        _time = time;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // Throws (and so refuses to start) for Off outside Development, and for an emergency Warn without a valid end.
        DatabaseRoleCheckDecision decision = DatabaseRoleCheckPolicy.Resolve(_options.Value, _environment, _time.GetUtcNow());
        DatabaseRoleCheckMode mode = decision.Mode;

        if (decision.EmergencyWarnUntil is { } until)
        {
            _logger.LogWarning(
                "EMERGENCY: Tenancy:DatabaseRoleCheck is Warn outside Development ({Environment}) until {Until:u}. An unsafe database " +
                "role will not stop the API, /health reports Degraded meanwhile, and after that time /health reports Unhealthy and " +
                "the API will not start. Fix the role and remove the setting.",
                _environment.EnvironmentName,
                until);
        }

        if (mode == DatabaseRoleCheckMode.Off)
        {
            return;
        }

        IReadOnlyList<string> violations;

        try
        {
            await using AsyncServiceScope scope = _scopes.CreateAsyncScope();
            violations = await scope.ServiceProvider.GetRequiredService<DatabaseRoleSafetyCheck>().FindViolationsAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Only the type is logged: driver messages can contain connection details.
            _logger.LogWarning(
                "The database role safety check could not run ({ExceptionType}). The health check will keep trying.",
                ex.GetType().Name);
            return;
        }

        if (violations.Count == 0)
        {
            _logger.LogInformation("The database role passed the safety check.");
            return;
        }

        foreach (string violation in violations)
        {
            _logger.LogWarning("Unsafe database role: {Violation}.", violation);
        }

        if (mode == DatabaseRoleCheckMode.Enforce)
        {
            throw new InvalidOperationException(
                "The application's database role is not safe (the database role check is Enforce). " +
                "Connect as the restricted runtime role created by the db-roles service; see docs/multi-tenancy/tenant-infrastructure.md.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// The same check as a readiness probe (/health only, not /health/live), cached briefly so probes do not hit the database
/// each time. Enforce mode reports Unhealthy on a violation. Warn mode in Development never changes the readiness status;
/// it only says so in the description. An emergency Warn outside Development reports Degraded on every probe while it
/// lasts and Unhealthy once it has ended. Responses carry only a generic description: never a role name, password or
/// connection string.
/// </summary>
internal sealed class DatabaseRoleHealthCheck : IHealthCheck
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);

    private readonly IServiceScopeFactory _scopes;
    private readonly IOptions<TenancyOptions> _options;
    private readonly IHostEnvironment _environment;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _checkedAt = DateTimeOffset.MinValue;
    private HealthCheckResult _last;

    public DatabaseRoleHealthCheck(IServiceScopeFactory scopes, IOptions<TenancyOptions> options, IHostEnvironment environment, TimeProvider time)
    {
        _scopes = scopes;
        _options = options;
        _environment = environment;
        _time = time;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        DatabaseRoleCheckDecision decision;

        try
        {
            decision = DatabaseRoleCheckPolicy.Resolve(_options.Value, _environment, _time.GetUtcNow());
        }
        catch (InvalidOperationException ex)
        {
            // An emergency Warn that has ended (or any configuration the startup check would refuse): never quietly healthy.
            return HealthCheckResult.Unhealthy(ex.Message);
        }

        if (decision.Mode == DatabaseRoleCheckMode.Off)
        {
            return HealthCheckResult.Healthy("The database role check is switched off.");
        }

        HealthCheckResult result = await CheckRoleAsync(decision.Mode, cancellationToken);

        // Not cached: re-evaluated on every probe, so the exception stays visible and its end takes effect at once.
        return decision.EmergencyWarnUntil is { } until && result.Status == HealthStatus.Healthy
            ? HealthCheckResult.Degraded($"Emergency: the database role check is in Warn mode until {until:u}. {result.Description}")
            : result;
    }

    private async Task<HealthCheckResult> CheckRoleAsync(DatabaseRoleCheckMode mode, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);

        try
        {
            if (_time.GetUtcNow() - _checkedAt < CacheFor)
            {
                return _last;
            }

            HealthCheckResult result;

            try
            {
                await using AsyncServiceScope scope = _scopes.CreateAsyncScope();
                IReadOnlyList<string> violations = await scope.ServiceProvider
                    .GetRequiredService<DatabaseRoleSafetyCheck>()
                    .FindViolationsAsync(cancellationToken);

                result = violations.Count == 0
                    ? HealthCheckResult.Healthy("The database role is safe.")
                    : mode == DatabaseRoleCheckMode.Enforce
                        ? HealthCheckResult.Unhealthy("The database role is not safe.")
                        : HealthCheckResult.Healthy("Warning: the database role is not safe (see the startup log).");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Not confirmed is not safe in Enforce mode, but it is not cached: the next probe tries again.
                return mode == DatabaseRoleCheckMode.Enforce
                    ? HealthCheckResult.Unhealthy("The database role could not be checked.")
                    : HealthCheckResult.Healthy("Warning: the database role could not be checked.");
            }

            _last = result;
            _checkedAt = _time.GetUtcNow();

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }
}
