using Supermarket.Domain;
using Xunit;

namespace Supermarket.Tests;

public sealed class HazardRulePolicyTests
{
    [Theory]
    [InlineData("SPILL_BROKEN_EQUIPMENT", 3, 1)]
    [InlineData("SPILL_BROKEN_EQUIPMENT", 600, 600)]
    [InlineData("PATHWAY_OBSTRUCTION", 5, 1)]
    [InlineData("PATHWAY_OBSTRUCTION", 1800, 600)]
    public void SupportsAiTimingBoundsAndNullableScalars(string code, int sustain, int clear)
    {
        var type = Type(code);
        var rule = Rule(type, sustain, clear);
        HazardRulePolicy.Validate(rule, type, .65m);
        Assert.Equal(.65m, HazardRulePolicy.MinConfidence(rule.ParametersJson, .65m));
    }

    [Theory]
    [InlineData("SPILL_BROKEN_EQUIPMENT", 2, 1, 0)]
    [InlineData("SPILL_BROKEN_EQUIPMENT", 601, 1, 0)]
    [InlineData("PATHWAY_OBSTRUCTION", 4, 1, 0)]
    [InlineData("PATHWAY_OBSTRUCTION", 1801, 1, 0)]
    [InlineData("PATHWAY_OBSTRUCTION", 5, 0, 0)]
    [InlineData("PATHWAY_OBSTRUCTION", 5, 601, 0)]
    [InlineData("PATHWAY_OBSTRUCTION", 5, 1, -1)]
    public void RejectsTimingOutsideAiBounds(string code, int sustain, int clear, int cooldown)
    {
        var type = Type(code);
        var rule = Rule(type, sustain, clear);
        rule.CooldownSec = cooldown;
        Assert.Equal("INVALID_RULE_TIMING", Assert.Throws<DomainException>(() => HazardRulePolicy.Validate(rule, type, .5m)).Code);
    }

    [Theory]
    [InlineData("{\"minConfidence\":0,\"minBlockRatio\":0,\"diffThreshold\":5,\"referenceVersion\":0}", 0)]
    [InlineData("{\"minConfidence\":1,\"minBlockRatio\":1,\"diffThreshold\":100,\"referenceVersion\":2147483647}", 1)]
    public void AcceptsParameterBounds(string parameters, int confidence) =>
        Assert.Equal(confidence, HazardRulePolicy.MinConfidence(parameters, .5m));

    [Theory]
    [InlineData("PATHWAY_OBSTRUCTION", "{\"minConfidence\":0.04}", 0.5, false)]
    [InlineData("PATHWAY_OBSTRUCTION", null, 0.04, false)]
    [InlineData("PATHWAY_OBSTRUCTION", "{\"minConfidence\":0.05}", 0.01, true)]
    [InlineData("PATHWAY_OBSTRUCTION", null, 0.05, true)]
    [InlineData("SPILL_BROKEN_EQUIPMENT", "{\"minConfidence\":0}", 0.5, true)]
    public void ObstructionConfidenceFollowsTheAiLowerBound(string code, string? parameters, double configuration, bool valid)
    {
        var type = Type(code);
        var rule = Rule(type); rule.ParametersJson = parameters;
        void Act() => HazardRulePolicy.Validate(rule, type, (decimal)configuration);
        if (valid) Act();
        else Assert.Equal("INVALID_HAZARD_CONFIDENCE", Assert.Throws<DomainException>(Act).Code);
    }

    [Theory]
    [InlineData("OTHER_OPERATIONAL_ISSUE")]
    [InlineData("FALLEN_PERSON")]
    [InlineData("EQUIPMENT_MALFUNCTION")]
    public void OnlyExistingMappedHazardCodesAreSupported(string code)
    {
        var type = Type(code);
        Assert.Equal("HAZARD_TYPE_UNSUPPORTED", Assert.Throws<DomainException>(() => HazardRulePolicy.Validate(Rule(type), type, .5m)).Code);
    }

    [Fact]
    public void RejectsMixedTargetsAndScalarThresholds()
    {
        var type = Type("PATHWAY_OBSTRUCTION");
        var mixed = Rule(type); mixed.EventTypeId = Guid.NewGuid();
        Assert.Equal("INVALID_RULE_TARGET", Assert.Throws<DomainException>(() => HazardRulePolicy.Validate(mixed, type, .5m)).Code);
        var scalar = Rule(type); scalar.WarningThreshold = 0;
        Assert.Equal("INVALID_HAZARD_THRESHOLDS", Assert.Throws<DomainException>(() => HazardRulePolicy.Validate(scalar, type, .5m)).Code);
        scalar = Rule(type); scalar.ThresholdUnit = "";
        Assert.Equal("INVALID_HAZARD_THRESHOLDS", Assert.Throws<DomainException>(() => HazardRulePolicy.Validate(scalar, type, .5m)).Code);
    }

    private static IncidentType Type(string code) => new() { IncidentTypeId = Guid.NewGuid(), Code = code };
    private static MonitoringRule Rule(IncidentType type, int sustain = 5, int clear = 1) => new()
    {
        OutcomeType = "INCIDENT", IncidentTypeId = type.IncidentTypeId, SustainSec = sustain, ClearDurationSec = clear, CooldownSec = 0
    };
}
