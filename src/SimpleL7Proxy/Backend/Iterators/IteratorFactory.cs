namespace SimpleL7Proxy.Backend.Iterators;

/// <summary>
/// Resolves matching backend hosts and creates request-scoped iterator instances.
/// </summary>
public static class IteratorFactory
{
    /// <summary>
    /// Creates an iterator for all priorities after resolving hosts for the request path.
    /// </summary>
    public static IHostIterator CreateSinglePassIterator(
        IEndpointMonitorService backendService,
        string loadBalanceMode,
        string requestPath,
        out string modifiedPath)
    {
        return CreateSinglePassIterator(
            backendService,
            loadBalanceMode,
            requestPath,
            Constants.AnyPriority,
            out modifiedPath);
    }

    /// <summary>
    /// Creates an iterator after resolving hosts for the request path and priority.
    /// </summary>
    public static IHostIterator CreateSinglePassIterator(
        IEndpointMonitorService backendService,
        string loadBalanceMode,
        string requestPath,
        int requestPriority,
        out string modifiedPath)
    {
        var hosts = ResolveHosts(
            backendService.RoutingSnapshot,
            requestPath,
            requestPriority,
            out modifiedPath);

        return new PerRequestHostIterator(hosts, loadBalanceMode);
    }

    /// <summary>Creates an iterator that preserves the supplied host order.</summary>
    public static IHostIterator CreateFixedOrderIterator(List<BaseHostHealth> hosts)
    {
        return new PerRequestHostIterator(hosts, loadBalanceMode: null);
    }

    internal static (List<BaseHostHealth> Hosts, string ModifiedPath) CreateSharedHostSnapshot(
        HostCollectionSnapshot snapshot,
        string loadBalanceMode,
        string requestPath,
        int requestPriority)
    {
        var hosts = ResolveHosts(
            snapshot,
            requestPath,
            requestPriority,
            out var modifiedPath);

        return (
            PerRequestHostIterator.CreateOrderedSnapshot(hosts, loadBalanceMode),
            modifiedPath);
    }

    /// <summary>
    /// Path-matches hosts for one request, then filters by request priority.
    /// Specific-path hosts win over catch-all. Does not apply priority-group ordering.
    /// </summary>
    internal static List<BaseHostHealth> ResolveHosts(
        HostCollectionSnapshot snapshot,
        string requestPath,
        int requestPriority,
        out string modifiedPath,
        bool protectedRouting = false)
    {
        var specificHosts = snapshot.SpecificPathHosts;
        var catchAllHosts = snapshot.CatchAllHosts;

        if (specificHosts.Count == 0 && catchAllHosts.Count == 0)
        {
            modifiedPath = requestPath;
            return [];
        }

        var (filteredHosts, path) = FilterHostsByPath(
            specificHosts,
            catchAllHosts,
            requestPath,
            protectedRouting);
        modifiedPath = path;

        if (requestPriority == Constants.AnyPriority)
            return filteredHosts;

        var acceptedHosts = new List<BaseHostHealth>(filteredHosts.Count);
        for (var index = 0; index < filteredHosts.Count; index++)
        {
            var host = filteredHosts[index];
            if (host.Config.AcceptsPriority(requestPriority))
                acceptedHosts.Add(host);
        }

        return acceptedHosts;
    }

    private static (List<BaseHostHealth> Hosts, string ModifiedPath) FilterHostsByPath(
        List<BaseHostHealth> specificHosts,
        List<BaseHostHealth> catchAllHosts,
        string requestPath,
        bool protectedRouting)
    {
        List<BaseHostHealth>? matchedHosts = null;
        string? strippedPath = null;
        var longestPrefix = -1;

        for (var index = 0; index < specificHosts.Count; index++)
        {
            var host = specificHosts[index];
            if (!protectedRouting && host.Config.IsSpinningDown)
                continue;

            var match = host.Config.SupportsPath(requestPath);
            if (!match.IsMatch)
                continue;

            if (protectedRouting)
            {
                // A less specific host must not take ownership because the intended host
                // disallows this caller, is unhealthy, or is spinning down during reload.
                var prefix = host.Config.PartialPath.Trim().AsSpan().TrimStart('/');
                if (prefix.EndsWith("/*", StringComparison.Ordinal))
                    prefix = prefix[..^2];
                var path = requestPath.AsSpan(1);
                if (path.Length > prefix.Length && path[prefix.Length] is not ('/' or '?'))
                    continue;
                if (prefix.Length < longestPrefix)
                    continue;
                if (prefix.Length > longestPrefix)
                {
                    matchedHosts?.Clear();
                    strippedPath = null;
                    longestPrefix = prefix.Length;
                }
            }
            matchedHosts ??= new List<BaseHostHealth>();
            strippedPath ??= match.StrippedPath;
            matchedHosts.Add(host);
        }

        if (matchedHosts != null)
            return (matchedHosts, strippedPath!);

        var catchAllMatchedHosts = new List<BaseHostHealth>(catchAllHosts.Count);
        for (var index = 0; index < catchAllHosts.Count; index++)
        {
            var host = catchAllHosts[index];
            if (!host.Config.IsSpinningDown)
                catchAllMatchedHosts.Add(host);
        }

        return (catchAllMatchedHosts, requestPath);
    }
}
