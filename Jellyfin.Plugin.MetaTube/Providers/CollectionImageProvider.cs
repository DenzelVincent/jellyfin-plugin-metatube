#if !__EMBY__
using Jellyfin.Plugin.MetaTube.Extensions;
using Jellyfin.Plugin.MetaTube.Helpers;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MetaTube.Providers;

/// <summary>
/// 演员合集的封面：合集 pid 是 person:&lt;guid&gt;，先解析到 Person 实体，再用该演员条目的
/// MetaTube 演员 pid 取照片作 Primary。用户手建的合集没有这个 pid，不受影响。
/// 不按 EnableActorCollections 门控：关掉开关后既有合集仍可换封面。
/// </summary>
public class CollectionImageProvider : BaseProvider, IRemoteImageProvider, IHasOrder
{
    private readonly ILibraryManager _libraryManager;

    public CollectionImageProvider(ILogger<CollectionImageProvider> logger, ILibraryManager libraryManager)
        : base(logger)
    {
        _libraryManager = libraryManager;
    }

    public bool Supports(BaseItem item)
    {
        if (item is not BoxSet)
            return false;

        var pid = item.GetPid(Plugin.ProviderId);
        return ActorCollectionSync.ParsePersonPid(pid) != Guid.Empty;
    }

    public IEnumerable<ImageType> GetSupportedImages(BaseItem item)
    {
        return new List<ImageType>
        {
            ImageType.Primary
        };
    }

    public async Task<IEnumerable<RemoteImageInfo>> GetImages(BaseItem item, CancellationToken cancellationToken)
    {
        if (!TryGetActorPid(item, out var provider, out var actorId))
            return Enumerable.Empty<RemoteImageInfo>();

        try
        {
            var actorInfo = await ApiClient.GetActorInfoAsync(provider, actorId, cancellationToken);
            if (actorInfo?.Images?.Any() != true)
                return Enumerable.Empty<RemoteImageInfo>();

            return actorInfo.Images.Select(image => new RemoteImageInfo
            {
                ProviderName = Name,
                Type = ImageType.Primary,
                Url = ApiClient.GetPrimaryImageApiUrl(actorInfo.Provider, actorInfo.Id, image, 0.66, true)
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 合集 pid 可能指向早已下架的演员：记 Warn 交空集合，不打断整条刮图链路。
            Logger.Warn("Fetch actor images for collection failed: {0} [{1}:{2}] {3}", item.Name, provider,
                actorId, ex.Message);
            return Enumerable.Empty<RemoteImageInfo>();
        }
    }

    private bool TryGetActorPid(BaseItem item, out string provider, out string actorId)
    {
        provider = string.Empty;
        actorId = string.Empty;

        var pid = item.GetPid(Plugin.ProviderId);
        var personId = ActorCollectionSync.ParsePersonPid(pid);
        if (personId == Guid.Empty)
            return false;

        if (_libraryManager.GetItemById(personId) is not Person person)
            return false;

        var personPid = person.GetPid(Plugin.ProviderId);
        if (string.IsNullOrEmpty(personPid.Provider) || string.IsNullOrEmpty(personPid.Id) ||
            ActorCollectionSync.ParsePersonPid(personPid) != Guid.Empty)
            return false;

        provider = personPid.Provider;
        actorId = personPid.Id;
        return true;
    }
}
#endif