using TBotPlatform.Contracts.Cache;
using TBotPlatform.Extension;
using ZiggyCreatures.Caching.Fusion;

namespace TBotPlatform.Contracts.Bots.States;

public abstract class BaseState(IFusionCache cacheService)
{
    protected readonly IFusionCache CacheService = cacheService;

    protected string StateName
        => GetType().Name;

    protected virtual async Task<T> GetValueStateOrNullFromCache<T>(int userId, CancellationToken cancellationToken)
    {
        CacheServiceCheck();

        var result = await CacheService.GetValueFromCollection<BaseStateInCache<T>>(GetCacheCollectionName(userId), GetCacheKeyName(), cancellationToken: cancellationToken);

        return result.IsSuccess
            ? result.Value.Value
            : default!;
    }

    protected virtual Task AddValueStateInCache<T>(int userId, T value, CancellationToken cancellationToken)
    {
        CacheServiceCheck();

        var data = new BaseStateInCache<T>
        {
            Value = value,
            Key = GetCacheKeyName(),
        };

        return CacheService.AddValueToCollection(GetCacheCollectionName(userId), data, cancellationToken: cancellationToken);
    }

    protected virtual Task RemoveValueStateInCache(int userId, CancellationToken cancellationToken)
    {
        CacheServiceCheck();

        return CacheService.RemoveValueFromCollection(GetCacheCollectionName(userId), GetCacheKeyName(), cancellationToken: cancellationToken);
    }

    protected virtual Task RemoveValuesInCache(int userId, CancellationToken cancellationToken)
    {
        CacheServiceCheck();

        return CacheService.RemoveCollection(GetCacheCollectionName(userId), cancellationToken: cancellationToken);
    }

    private void CacheServiceCheck()
    {
        if (CacheService.IsNotNull())
        {
            return;
        }

        throw new NotImplementedException($"For state {StateName} the {nameof(IFusionCache)} interface is not implemented");
    }

    private string GetCacheKeyName()
        => StateName;

    private static string GetCacheCollectionName(int userId)
        => $"Temp_{userId}";
}
