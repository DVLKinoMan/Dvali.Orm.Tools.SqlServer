using Microsoft.CodeAnalysis.CSharp;

namespace Dvali.Orm.Tools.SqlServer;

/// <summary>
/// The endpoints chosen with --open and --authorize
/// </summary>
internal sealed class EndpointSelection
{
    private static readonly string[] Kinds = { "View", "Add", "Edit", "Delete" };

    private readonly List<Endpoint> _endpoints;

    private EndpointSelection(List<Endpoint> endpoints) => _endpoints = endpoints;

    public IEnumerable<string> Interfaces => _endpoints.Select(endpoint =>
        endpoint.Authorized ? $"IDvlAuthorized{endpoint.Kind}Endpoints" : $"IDvl{endpoint.Kind}Endpoints");

    /// <summary>
    /// Role properties to declare in the controller. Endpoints without named roles use the default of their interface.
    /// </summary>
    public IEnumerable<(string Name, string Source)> RoleProperties => _endpoints
        .Where(endpoint => endpoint.Roles.Count > 0)
        .Select(endpoint => ($"{endpoint.Kind}Roles",
            $"public static string {endpoint.Kind}Roles => {SyntaxFactory.Literal(string.Join(",", endpoint.Roles))};"));

    public static bool IsEndpointInterface(string typeName) => Kinds.Any(kind =>
        typeName == $"IDvl{kind}Endpoints" || typeName == $"IDvlAuthorized{kind}Endpoints");

    /// <summary>
    /// Returns null when neither option is used
    /// </summary>
    public static EndpointSelection? Parse(string[]? open, string[]? authorize)
    {
        var endpoints = new List<Endpoint>();
        foreach (var value in open ?? Array.Empty<string>())
        {
            var kind = ParseKind(value, "--open");
            if (endpoints.All(endpoint => endpoint.Kind != kind))
                endpoints.Add(new Endpoint(kind, false, new List<string>()));
        }

        foreach (var value in authorize ?? Array.Empty<string>())
        {
            var parts = value.Split('=', 2);
            var kind = ParseKind(parts[0], "--authorize");
            var roles = parts.Length == 1
                ? Array.Empty<string>()
                : parts[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && roles.Length == 0)
                throw new ArgumentException($"'{value}' names no role. Use '{parts[0]}' for the default role, or '{parts[0]}=Admin'.");

            var endpoint = endpoints.FirstOrDefault(endpoint => endpoint.Kind == kind);
            if (endpoint is { Authorized: false })
                throw new ArgumentException($"'{parts[0]}' is used with both --open and --authorize. Choose one.");
            if (endpoint is null)
                endpoints.Add(endpoint = new Endpoint(kind, true, new List<string>()));
            endpoint.Roles.AddRange(roles.Except(endpoint.Roles));
        }

        return endpoints.Count == 0
            ? null
            : new EndpointSelection(endpoints.OrderBy(endpoint => Array.IndexOf(Kinds, endpoint.Kind)).ToList());
    }

    private static string ParseKind(string value, string option) =>
        Kinds.FirstOrDefault(kind => kind.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException(
            $"Unknown endpoint '{value}' for {option}. Use view, add, edit or delete. " +
            "Put several roles in quotes, for example --authorize \"edit=Admin,Manager\".");

    private sealed record Endpoint(string Kind, bool Authorized, List<string> Roles);
}
