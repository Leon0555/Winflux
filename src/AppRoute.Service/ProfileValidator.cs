using System.Net;
using System.Text.RegularExpressions;
using AppRoute.Contracts;

namespace AppRoute.Service;

public static partial class ProfileValidator
{
    public static IReadOnlyList<ProtocolError> Validate(Profile? profile)
    {
        var errors = ContractValidation.Validate(profile).ToList();
        void Invalid(string field) => errors.Add(new("invalid_request", "Invalid configuration value.", false, field));
        if (profile is null)
            return errors;
        if (!Text(profile.Name, 128) || profile.Proxies?.Count > 128 || profile.Rules?.Count > 512)
            Invalid("profile");
        if (profile.Proxies is not null)
            foreach (var proxy in profile.Proxies)
            {
                if (proxy is null)
                    continue;
                if (!Text(proxy.Name, 128) || !Host(proxy.Host) || (proxy.SecretId is not null && !Secret().IsMatch(proxy.SecretId)))
                    Invalid("proxies");
            }
        if (profile.Rules is not null)
            foreach (var rule in profile.Rules)
            {
                if (rule is null)
                    continue;
                if (!Text(rule.Name, 128) || !Text(rule.MatchValue, 1024))
                    Invalid("rules");
                if (rule.MatchKind is MatchKind.Executable or MatchKind.Directory && !CanonicalPath(rule.MatchValue))
                    Invalid("rules.matchValue");
                if (rule.MatchKind == MatchKind.PackageIdentity && !Package().IsMatch(rule.MatchValue ?? ""))
                    Invalid("rules.matchValue");
                Check(rule.Hosts, Host, "rules.hosts");
                Check(rule.IpOrCidrs, Address, "rules.ipOrCidrs");
                // v1 draft exclusion grammar: a host, address or CIDR; no implicit glob/path interpretation.
                Check(rule.Exclusions, s => Host(s) || Address(s), "rules.exclusions");
                if (rule.Ports?.Count > 128 || (rule.Action != RuleAction.Proxy && rule.AllowDirectOnProxyFailure))
                    Invalid("rules.ports/policy");
            }
        return errors;

        void Check(IReadOnlyList<string>? values, Func<string, bool> valid, string field)
        {
            if (values is null || values.Count > 128 || values.Any(s => s is null || !valid(s)))
                Invalid(field);
        }
    }

    private static bool Text(string? value, int max) => !string.IsNullOrWhiteSpace(value) && value.Length <= max && !value.Any(char.IsControl);
    public static bool Host(string? value)
    {
        if (!Text(value, 253) || value != value!.Trim() || value.IndexOfAny(['[', ']', '%']) >= 0)
            return false;
        if (IPAddress.TryParse(value, out _))
            return !value!.Contains('%');
        return value!.Split('.').All(s => s.Length is > 0 and <= 63 && Label().IsMatch(s));
    }
    private static bool Address(string value)
    {
        var parts = value.Split('/');
        if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out var address) || parts[0].Contains('%'))
            return false;
        return parts.Length == 1 ||
            (parts[1].Length > 0 &&
            parts[1].All(char.IsAsciiDigit) && int.TryParse(parts[1], out int bits) && bits >= 0 &&
            bits <= address.GetAddressBytes().Length * 8);
    }
    private static bool CanonicalPath(string? value)
    {
        if (value is null ||
            value.Length > 1024 || value.Length < 3 || !char.IsAsciiLetter(value[0]) || value[1] != ':' ||
            value[2] != '\\' || value.Contains('/') ||
            value.IndexOfAny(['*', '?', '"', '<', '>', '|']) >= 0 || value[2..].Contains(':'))
            return false;
        try
        {
            return string.Equals(Path.GetFullPath(value), value, StringComparison.OrdinalIgnoreCase) &&
                !value.Split('\\').Skip(1).Any(p => p.EndsWith('.') || p.EndsWith(' '));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?$")] private static partial Regex Label();
    [GeneratedRegex("^[A-Za-z0-9._-]{1,128}$")] private static partial Regex Secret();
    [GeneratedRegex("^[A-Za-z0-9.-]{1,200}_[A-Za-z0-9]{1,32}$")] private static partial Regex Package();
}
