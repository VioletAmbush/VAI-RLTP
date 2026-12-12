using Microsoft.Extensions.DependencyInjection;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;

namespace VAI.RLTP.Services;

[Injectable(InjectionType.Singleton)]
public sealed class FikaRaidGuard
{
    private readonly Lazy<Func<MongoId, bool>> _shouldSkip;
    private readonly ISptLogger<FikaRaidGuard> _logger;

    public FikaRaidGuard(IServiceProvider services, ISptLogger<FikaRaidGuard> logger)
        : this(services, logger, () => AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(assembly => assembly.GetName().Name == "FikaServer")
            ?.GetType("FikaServer.Services.MatchService", throwOnError: true))
    { }

    internal FikaRaidGuard(IServiceProvider services, ISptLogger<FikaRaidGuard> logger, Func<Type?> findMatchService)
    {
        _logger = logger;
        // Resolve on the first raid end, after all optional mods have loaded.
        _shouldSkip = new Lazy<Func<MongoId, bool>>(() => Bind(services, findMatchService()));
    }

    public bool ShouldSkipRaidEnd(MongoId sessionId)
    {
        try
        {
            return _shouldSkip.Value(sessionId);
        }
        catch (Exception exception)
        {
            _logger.Error($"RLTP could not check Fika spectator status for {sessionId}; "
                + $"skipping raid-end changes to protect the profile: {exception.GetBaseException().Message}");
            return true;
        }
    }

    private static Func<MongoId, bool> Bind(IServiceProvider services, Type? matchServiceType)
    {
        if (matchServiceType is null)
        {
            return _ => false;
        }

        // Optional integration: use Fika's own match state without requiring its DLL.
        var getMatch = matchServiceType.GetMethod("GetMatchIdByPlayer", [typeof(MongoId)])
            ?? throw new MissingMethodException(matchServiceType.FullName, "GetMatchIdByPlayer");
        var getPlayer = matchServiceType.GetMethod("GetPlayerInMatch", [typeof(MongoId), typeof(MongoId)])
            ?? throw new MissingMethodException(matchServiceType.FullName, "GetPlayerInMatch");
        var spectator = getPlayer.ReturnType.GetProperty("IsSpectator")
            ?? throw new MissingMemberException(getPlayer.ReturnType.FullName, "IsSpectator");
        var matchService = services.GetRequiredService(matchServiceType);

        return sessionId =>
        {
            var matchId = (MongoId?)getMatch.Invoke(matchService, [sessionId]);
            if (matchId is null)
            {
                return false;
            }

            var player = getPlayer.Invoke(matchService, [matchId.Value, sessionId]);
            // Match Fika's EndLocalRaidOverride, including a player removed mid-lookup.
            return player is null || (bool)spectator.GetValue(player)!;
        };
    }
}
