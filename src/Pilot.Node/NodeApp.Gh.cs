using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Pilot.Node.Flights;

namespace Pilot.Node;

public static partial class NodeApp
{
    /// <summary>
    /// Every gh call an HTTP route makes is counted under the route's name (#1403), so a loop behind a route (the repo status refresh, say)
    /// can be traced from node.log as <c>NodeApp &lt;route&gt; &gt; GhCli.&lt;Method&gt;</c>. A route or a commander that names a narrower scope of its
    /// own replaces this one while it lasts.
    /// </summary>
    internal static void UseGhRouteScope(IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        using var ghScope = GhCallCounter.Scope(GhOuterOf(context));
        await next(context);
    });

    /// <summary>
    /// The gh line of <c>pilot status</c> (<c>NodeInfo.GhCalls</c>): the node's own count of the last closed window, and GitHub's word on what is
    /// left of the account's budget beside it (#1403); null when neither has anything.
    /// </summary>
    internal static string? GhStatusLine(NodeTraffic traffic) =>
        string.Join("; ", new[] { traffic.GhCalls.Last()?.StatusLine(), traffic.GhBudget.Line() }.OfType<string>()) is { Length: > 0 } gh ? gh : null;

    /// <summary>The outer caller a request's gh calls are counted under: <c>NodeApp</c> and the matched route's pattern, or the path where no route matched.</summary>
    internal static string GhOuterOf(HttpContext context) =>
        $"NodeApp {(context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? context.Request.Path.Value ?? "/"}";
}
