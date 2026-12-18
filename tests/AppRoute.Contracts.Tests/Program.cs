using System.Text.Json;
using AppRoute.Contracts;

int count = 0, failed = 0;
void Check(string name, bool ok) { count++; if (!ok) { failed++; Console.WriteLine($"FAIL {name}"); } }
bool Invalid(Profile? p, string field) => ContractValidation.Validate(p).Any(e => e.Field == field);
var proxy = new Proxy { Id = Guid.NewGuid(), Name = "p", Host = "example.com", Port = 1, Kind = ProxyKind.Socks5 };
var rule = new Rule { Id = Guid.NewGuid(), Name = "r", MatchKind = MatchKind.Executable, MatchValue = @"C:\a.exe", Action = RuleAction.Proxy, ProxyId = proxy.Id };
var profile = new Profile { Id = Guid.NewGuid(), Name = "p", Proxies = [proxy], Rules = [rule] };
Check("valid baseline", ContractValidation.Validate(profile).Count == 0);
Check("null profile", Invalid(null, "profile"));
Check("null proxies", Invalid(profile with { Proxies = null! }, "proxies"));
Check("null rules", Invalid(profile with { Rules = null! }, "rules"));
Check("null proxy item", Invalid(profile with { Proxies = [null!] }, "proxies"));
Check("null rule item", Invalid(profile with { Rules = [null!] }, "rules"));
Check("duplicate proxy", Invalid(profile with { Proxies = [proxy, proxy] }, "proxies"));
Check("duplicate rule", Invalid(profile with { Rules = [rule, rule] }, "rules"));
Check("missing proxy reference", Invalid(profile with { Rules = [rule with { ProxyId = Guid.NewGuid() }] }, "rules.proxyId"));
Check("null proxy reference", Invalid(profile with { Rules = [rule with { ProxyId = null }] }, "rules.proxyId"));
Check("unexpected proxy reference", Invalid(profile with { Rules = [rule with { Action = RuleAction.Block }] }, "rules.proxyId"));
Check("invalid kind", Invalid(profile with { Proxies = [proxy with { Kind = (ProxyKind)999 }] }, "proxies"));
Check("invalid match kind", Invalid(profile with { Rules = [rule with { MatchKind = (MatchKind)999 }] }, "rules"));
Check("invalid action", Invalid(profile with { Rules = [rule with { Action = (RuleAction)999 }] }, "rules"));
Check("invalid port", Invalid(profile with { Proxies = [proxy with { Port = 65536 }] }, "proxies"));
Check("empty secret", Invalid(profile with { Proxies = [proxy with { SecretId = " " }] }, "proxies.secretId"));
Check("lock and fallback", Invalid(profile with { Rules = [rule with { NetworkLock = true, AllowDirectOnProxyFailure = true }] }, "rules"));
Check("direct lock", Invalid(profile with { Rules = [rule with { Action = RuleAction.Direct, ProxyId = null, NetworkLock = true }] }, "rules.action"));
foreach (var (name, r, field) in new (string, Rule, string)[] {
 ("null hosts", rule with { Hosts = null! }, "rules.hosts"), ("null cidrs", rule with { IpOrCidrs = null! }, "rules.ipOrCidrs"), ("null exclusions", rule with { Exclusions = null! }, "rules.exclusions"), ("null ports", rule with { Ports = null! }, "rules.ports"),
 ("blank host", rule with { Hosts = ["ok", " "] }, "rules.hosts"), ("null cidr item", rule with { IpOrCidrs = [null!] }, "rules.ipOrCidrs"), ("blank exclusion", rule with { Exclusions = [""] }, "rules.exclusions"), ("null port item", rule with { Ports = [null!] }, "rules.ports"), ("reversed range", rule with { Ports = [new(2, 1)] }, "rules.ports"), ("zero range", rule with { Ports = [new(0, 1)] }, "rules.ports"), ("large range", rule with { Ports = [new(1, 65536)] }, "rules.ports") }) Check(name, Invalid(profile with { Rules = [r] }, field));
Check("inclusive port bounds", ContractValidation.Validate(profile with { Rules = [rule with { Ports = [new(1, 65535)] }] }).Count == 0);
string json = JsonSerializer.Serialize(profile, WireJson.CreateOptions());
bool Rejected(string s) { try { JsonSerializer.Deserialize<Profile>(s, WireJson.CreateOptions()); return false; } catch (JsonException) { return true; } }
Check("unknown root field", Rejected(json.Insert(1, "\"extra\":1,")));
Check("unknown nested field", Rejected(json.Replace("\"host\":", "\"extra\":1,\"host\":")));
foreach (var value in new[] { "0", "999", "\"0\"", "\"999\"", "\"NoSuchKind\"" }) Check("enum " + value, Rejected(json.Replace("\"Socks5\"", value)));
foreach (var address in new[] { "192.0.2.7", "proxy.example.com", "PROXY-01", "proxy.example.com.", "例子.example" })
    Check("valid daily upstream " + address, DailyRoutingValidation.NormalizeUpstreamAddress(address) is not null);
foreach (var address in new[] { "", " proxy.example.com", "http://proxy.example.com", "proxy.example.com:1080", "proxy/path", "proxy..example", "-proxy.example", "proxy_under.example", "0.0.0.0", "224.0.0.1", "127.1", "999.1.2.3", "::1" })
    Check("invalid daily upstream " + address, DailyRoutingValidation.NormalizeUpstreamAddress(address) is null);
Console.WriteLine($"Contracts: {count - failed}/{count} passed; {failed} failed");
return failed == 0 ? 0 : 1;
