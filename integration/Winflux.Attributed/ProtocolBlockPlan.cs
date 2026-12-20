using System.Net.Sockets;

namespace AppRoute.Service;

// Input to supplemental ALE blocks only. Existing IPv4 TCP decisions stay in AttributedBridge.
// Every clause requires an exact app ID, an owner match and a non-loopback connection.
// Only a winning Proxy rule may use the guarded IPv4 DNS path.
internal readonly record struct ProtocolBlockClause(string NtPath, AddressFamily Family, DriverRuleAction RuleAction)
{
    public bool NonTcpOnly => Family == AddressFamily.InterNetwork;
}

internal sealed class ProtocolBlockPlan
{
    internal byte[] OwnerSid
    {
        get;
    }
    internal IReadOnlyList<ProtocolBlockClause> Clauses
    {
        get;
    }

    internal ProtocolBlockPlan(ExperimentalDriverPolicy policy)
    {
        OwnerSid = policy.OwnerSid.ToArray();
        var clauses = new List<ProtocolBlockClause>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in policy.Rules)
        {
            // DailyAttributedRuntime resolves the first enabled rule for an exact executable.
            string path = rule.ApplicationId.NtPath;
            if (!seen.Add(path))
                continue;
            if (rule.Action == DriverRuleAction.Direct)
                continue;
            if (rule.Action is not (DriverRuleAction.Proxy or DriverRuleAction.Block))
                throw new InvalidDataException("Unknown rule action.");
            clauses.Add(new(path, AddressFamily.InterNetwork, rule.Action));
            clauses.Add(new(path, AddressFamily.InterNetworkV6, rule.Action));
        }
        Clauses = clauses.AsReadOnly();
    }
}
