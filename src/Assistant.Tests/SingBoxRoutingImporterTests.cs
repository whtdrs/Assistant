using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class SingBoxRoutingImporterTests
{
    private static string BuildConfig(string routeRules, string final = "proxy") => $$"""
    {
      "outbounds": [
        { "type": "direct", "tag": "direct" },
        { "type": "block", "tag": "block" },
        { "type": "vless", "tag": "proxy", "server": "proxy.example", "server_port": 443,
          "uuid": "d4c3b2a1-1111-2222-3333-0123456789ab" }
      ],
      "route": {
        "final": "{{final}}",
        "rules": [ {{routeRules}} ]
      }
    }
    """;

    [Fact]
    public void ParsesSupportedConditionsAndOutboundActions()
    {
        var json = BuildConfig("""
          { "action": "route", "domain": ["example.com"], "outbound": "direct" },
          { "action": "route", "domain_suffix": ["ads.example"], "outbound": "block" },
          { "action": "route", "domain_keyword": ["video"], "outbound": "proxy" },
          { "action": "route", "ip_cidr": ["192.0.2.0/24"], "outbound": "direct" },
          { "action": "route", "process_name": ["telegram.exe"], "outbound": "direct" }
        """);

        var rules = SingBoxRoutingImporter.Parse(json);

        Assert.Equal(5, rules.Count);
        Assert.Equal(VpnRoutingMatchType.Domain, rules[0].MatchType);
        Assert.Equal(VpnRoutingAction.Direct, rules[0].Action);
        Assert.Equal(VpnRoutingAction.Block, rules[1].Action);
        Assert.Equal(VpnRoutingAction.Proxy, rules[2].Action);
        Assert.Equal(VpnRoutingMatchType.IpCidr, rules[3].MatchType);
        Assert.Equal(VpnRoutingMatchType.ProcessName, rules[4].MatchType);
    }

    [Fact]
    public void ExpandsMultipleValuesIntoIndependentNormalizedRules()
    {
        var json = BuildConfig(
            """{ "action": "route", "domain_suffix": ["A.example", "b.example"], "outbound": "direct" }""");

        var rules = SingBoxRoutingImporter.Parse(json);

        Assert.Equal(new[] { "a.example", "b.example" }, rules.Select(rule => rule.Value));
    }

    [Theory]
    [InlineData("""{ "action": "reject", "domain": ["example.com"], "outbound": "block" }""")]
    [InlineData("""{ "action": "route", "domain": ["example.com"], "outbound": "missing" }""")]
    [InlineData("""{ "action": "route", "domain": ["*.example.com"], "outbound": "direct" }""")]
    [InlineData("""{ "action": "route", "domain": ["example.com"], "process_name": ["app.exe"], "outbound": "direct" }""")]
    [InlineData("""{ "action": "route", "rule_set": ["geosite-ads"], "outbound": "block" }""")]
    public void RejectsUnsupportedOrUnsafeRuleShapes(string rule)
    {
        var json = BuildConfig(rule);

        Assert.ThrowsAny<Exception>(() => SingBoxRoutingImporter.Parse(json));
    }

    [Fact]
    public void RejectsNonProxyDefaultOutbound()
    {
        var json = BuildConfig(
            """{ "action": "route", "domain": ["example.com"], "outbound": "direct" }""",
            final: "direct");

        Assert.Throws<NotSupportedException>(() => SingBoxRoutingImporter.Parse(json));
    }

    [Fact]
    public void RejectsUnknownOutboundTypesInsteadOfAssumingProxy()
    {
        const string json = """
        {
          "outbounds": [
            { "type": "selector", "tag": "proxy" }
          ],
          "route": {
            "final": "proxy",
            "rules": []
          }
        }
        """;

        Assert.Throws<NotSupportedException>(() => SingBoxRoutingImporter.Parse(json));
    }

    [Fact]
    public void RejectsDuplicateOutboundTags()
    {
        const string json = """
        {
          "outbounds": [
            { "type": "direct", "tag": "same" },
            { "type": "block", "tag": "same" }
          ],
          "route": { "final": "same", "rules": [] }
        }
        """;

        Assert.Throws<InvalidOperationException>(() => SingBoxRoutingImporter.Parse(json));
    }

    [Fact]
    public void RejectsUnknownRouteProperties()
    {
        const string json = """
        {
          "outbounds": [{ "type": "vless", "tag": "proxy" }],
          "route": { "final": "proxy", "rules": [], "rule_set": [] }
        }
        """;

        Assert.Throws<NotSupportedException>(() => SingBoxRoutingImporter.Parse(json));
    }

    [Fact]
    public void RejectsDuplicateJsonProperties()
    {
        const string json = """
        {
          "outbounds": [
            { "type": "direct", "tag": "direct", "tag": "proxy" },
            { "type": "vless", "tag": "proxy" }
          ],
          "route": { "final": "proxy", "rules": [] }
        }
        """;

        Assert.Throws<InvalidOperationException>(() => SingBoxRoutingImporter.Parse(json));
    }

    [Fact]
    public void RejectsMoreThanConfiguredRuleValueLimit()
    {
        var values = string.Join(",", Enumerable.Range(0, 129)
            .Select(index => string.Concat("\"", "host", index, ".example", "\"")));
        var rule = string.Concat(
            "{ \"action\": \"route\", \"domain\": [", values,
            "], \"outbound\": \"direct\" }");
        var json = BuildConfig(rule);

        Assert.Throws<InvalidOperationException>(() => SingBoxRoutingImporter.Parse(json));
    }

    [Fact]
    public void RejectsConfigurationLargerThanTwoMegabytes()
    {
        var json = BuildConfig(string.Empty) + new string(' ', 2 * 1024 * 1024);

        Assert.Throws<InvalidOperationException>(() => SingBoxRoutingImporter.Parse(json));
    }
    [Fact]
    public void ParsesNativeRejectActionWithoutOutbound()
    {
        var json = BuildConfig(
            """{ "action": "reject", "domain": ["ads.example"] }""");

        var rule = Assert.Single(SingBoxRoutingImporter.Parse(json));

        Assert.Equal(VpnRoutingAction.Block, rule.Action);
        Assert.Equal("ads.example", rule.Value);
    }

    [Fact]
    public void RejectsMultipleProxyOutboundsBecauseTargetsCannotBePreserved()
    {
        const string json = """
        {
          "outbounds": [
            { "type": "vless", "tag": "primary", "server": "one.example", "server_port": 443,
              "uuid": "d4c3b2a1-1111-2222-3333-0123456789ab" },
            { "type": "trojan", "tag": "secondary", "server": "two.example", "server_port": 443,
              "password": "test" }
          ],
          "route": {
            "final": "primary",
            "rules": [
              { "action": "route", "domain": ["example.com"], "outbound": "secondary" }
            ]
          }
        }
        """;

        Assert.Throws<NotSupportedException>(() => SingBoxRoutingImporter.Parse(json));
    }

}
