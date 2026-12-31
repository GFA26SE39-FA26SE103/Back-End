using System.Text.Json;
using Supermarket.Domain.CheckoutCounters;
namespace Supermarket.Domain;

public sealed class IncidentType : TrackedEntity
{
    public Guid IncidentTypeId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public bool RequiresBeforePhoto { get; set; }
    public string Status { get; set; } = "ACTIVE";
}
public sealed class MonitoringRule : TrackedEntity
{
    public Guid RuleId { get; set; }
    public Guid ConfigId { get; set; }
    public Guid? EventTypeId { get; set; }
    public Guid? IncidentTypeId { get; set; }
    public string OutcomeType { get; set; } = "OPERATIONAL_EVENT";
    public decimal? WarningThreshold { get; set; }
    public decimal? CriticalThreshold { get; set; }
    public string? ThresholdUnit { get; set; }
    public int SustainSec { get; set; } = 30;
    public int CooldownSec { get; set; } = 300;
    public int ClearDurationSec { get; set; } = 60;
    public string? ParametersJson { get; set; }
    public bool Enabled { get; set; } = true;
}
public sealed record MeasurementDefinition(string Unit, decimal Warning, decimal Critical);
public sealed record RuntimeMeasurementDefinition(string Mode, string Unit, bool Supported, string? Reason);
public static class MonitoringPolicy
{
    public const string DensityMode = "CROWD_DENSITY";
    public const string DensityUnit = "PEOPLE_PER_M2";

    public static bool SupportsCongestion(OperationalEventType type) =>
        type.Code == "CONGESTION" && type.MeasurementType is "PEOPLE_COUNT" or DensityMode;

    public static bool ValidDensityArea(decimal? areaM2) =>
        areaM2 is >= 0.01m and <= 9999999999.99m && decimal.Round(areaM2.Value, 2) == areaM2;

    public static string? OperationalEventCode(string incidentCode) => incidentCode switch
    {
        "LONG_QUEUE" => "LONG_QUEUE",
        "EXCESSIVE_WAITING_TIME" => "EXCESSIVE_WAIT",
        "OVERCROWDING_CONGESTION" => "CONGESTION",
        "CHECKOUT_CAPACITY_ISSUE" => "CHECKOUT_CAPACITY",
        _ => null
    };
    public static string? OperationalEventCode(IncidentType type) => OperationalEventCode(type.Code);
    /// <summary>Long Queue in a checkout zone counts people inside the enabled counters' Lane ROIs.</summary>
    public const string CheckoutQueueMode = "CHECKOUT_QUEUE_LENGTH";
    /// <summary>Queue and waiting-time rules only make sense at checkout counters; other crowding is Congestion.</summary>
    public static bool RequiresCheckoutZone(string? eventTypeCode) => eventTypeCode is "LONG_QUEUE" or "EXCESSIVE_WAIT";
    /// <summary>Rules evaluated from checkout counter mappings (Lane/Staff/Service ROIs) instead of a zone ROI.</summary>
    public static bool UsesCheckoutRuntime(string? eventTypeCode, string? zoneType) =>
        eventTypeCode == "CHECKOUT_CAPACITY" || zoneType == "CHECKOUT" && RequiresCheckoutZone(eventTypeCode);
    public static bool IsCheckoutMode(string? mode) => mode is "CHECKOUT_CAPACITY" or "WAITING_TIME" or CheckoutQueueMode;
    public static RuntimeMeasurementDefinition CheckoutRuntimeDefinition(MonitoringRule rule, OperationalEventType type)
    {
        var definition = RuntimeDefinition(rule, type);
        return type.Code == "LONG_QUEUE" && definition.Supported ? definition with { Mode = CheckoutQueueMode } : definition;
    }
    public static int RecoverySeconds(MonitoringRule rule) => rule.ClearDurationSec;
    public static RuntimeMeasurementDefinition RuntimeDefinition(MonitoringRule rule, OperationalEventType type)
    {
        if (type.Code=="CHECKOUT_CAPACITY")
            return rule.ThresholdUnit=="PEOPLE_PER_STAFFED_COUNTER"
                ? new("CHECKOUT_CAPACITY","PEOPLE_PER_STAFFED_COUNTER",true,null)
                : new("CHECKOUT_CAPACITY",rule.ThresholdUnit??"",false,"Checkout capacity requires configured PEOPLE_PER_STAFFED_COUNTER thresholds.");
        if (type.Code=="EXCESSIVE_WAIT" && type.MeasurementType=="WAITING_TIME" && rule.ThresholdUnit=="MINUTES")
            return new("WAITING_TIME","MINUTES",true,null);
        if (type.Code=="LONG_QUEUE" && type.MeasurementType=="QUEUE_LENGTH" && rule.ThresholdUnit=="PEOPLE")
            return new("QUEUE_LENGTH","PEOPLE",true,null);
        if (SupportsCongestion(type))
            return rule.ThresholdUnit == DensityUnit
                ? new(DensityMode, DensityUnit, true, null)
                : new("UNSUPPORTED", rule.ThresholdUnit??"", false, "Congestion requires people per m² thresholds.");
        return new(type.MeasurementType??"UNSUPPORTED",rule.ThresholdUnit??"",false,"This measurement has no runtime yet; keep its rule disabled in Draft.");
    }
    public static void ValidateForActivation(MonitoringRule rule, OperationalEventType type, bool requireDualThresholds = false)
    {
        Validate(rule,type,requireDualThresholds);
        var runtime=RuntimeDefinition(rule,type);
        Rules.Require(!rule.Enabled || runtime.Supported,"RULE_RUNTIME_UNSUPPORTED",runtime.Reason??"Measurement runtime is unsupported.");
    }
    // Agreed defaults only. Checkout thresholds must be explicitly configured.
    public static MeasurementDefinition? Definition(OperationalEventType type) => (type.Code, type.MeasurementType) switch
    {
        ("LONG_QUEUE", "QUEUE_LENGTH") => new("PEOPLE", 3, 5),
        ("EXCESSIVE_WAIT", "WAITING_TIME") => new("MINUTES", 4, 8),
        ("CONGESTION", "PEOPLE_COUNT" or DensityMode) => new(DensityUnit, 2, 3),
        _ => null
    };
    public static void Confidence(decimal value)
    {
        Rules.Confidence(value);
        Rules.Require(decimal.Round(value, 4) == value, "INVALID_CONFIDENCE", "Confidence must use at most four decimal places.");
    }
    public static void Validate(MonitoringRule rule, OperationalEventType type, bool requireDualThresholds = false)
    {
        Rules.Require(rule.OutcomeType == "OPERATIONAL_EVENT" && rule.EventTypeId is not null && rule.IncidentTypeId is null,
            "INVALID_RULE_TARGET", "Monitoring rules require an operational event type.");
        Rules.Require(!rule.Enabled || type.Status == "ACTIVE", "OPERATIONAL_EVENT_TYPE_INACTIVE", "Enabled rules require an active operational event type.");
        Rules.Require(rule.WarningThreshold is { } warning && rule.CriticalThreshold is { } critical
            && warning >= 0 && critical > warning
            && critical <= 99999999999999.9999m && decimal.Round(warning, 4) == warning
            && decimal.Round(critical, 4) == critical,
            "INVALID_THRESHOLDS", "Use 0 <= warning < critical, at most four decimal places, within decimal(18,4).");
        rule.ThresholdUnit = Rules.Text(rule.ThresholdUnit, 30, "Threshold unit");
        Rules.Require(rule.SustainSec >= 0 && rule.CooldownSec >= 0 && rule.ClearDurationSec is >= 1 and <= 86400,
            "INVALID_RULE_TIMING", "Sustain and cooldown must be non-negative; clear duration must be from 1 to 86400 seconds.");
        var checkout = type.Code == "CHECKOUT_CAPACITY";
        if (checkout && rule.Enabled)
        {
            Rules.Require(rule.WarningThreshold > 0, "INVALID_THRESHOLDS", "Checkout thresholds require 0 < warning < critical.");
            Rules.Require(rule.ThresholdUnit == "PEOPLE_PER_STAFFED_COUNTER", "INVALID_RULE_UNIT", "Checkout capacity requires PEOPLE_PER_STAFFED_COUNTER thresholds.");
            _ = CheckoutRuleParameters.Parse(rule.ParametersJson);
        }
        else
        {
            var definition = Definition(type);
            Rules.Require(!rule.Enabled || definition is not null, "RULE_UNSUPPORTED", "This measurement is not ready; keep its rule disabled in Draft.");
            if (definition is not null && rule.Enabled)
            {
                var runtime=RuntimeDefinition(rule,type);
                var unit=runtime.Supported ? runtime.Unit : definition.Unit;
                Rules.Require(rule.ThresholdUnit == unit, "INVALID_RULE_UNIT", $"The measurement requires {unit} and an explicit matching measurement mode.");
            }
        }
        if (rule.ThresholdUnit == "PEOPLE" && (rule.Enabled || requireDualThresholds))
            Rules.Require(decimal.Truncate(rule.WarningThreshold!.Value) == rule.WarningThreshold && decimal.Truncate(rule.CriticalThreshold!.Value) == rule.CriticalThreshold,
                "INVALID_THRESHOLDS", "Thresholds must be whole people counts.");
        Rules.Optional(rule.ParametersJson, 16000, "Rule parameters");
        if (rule.ParametersJson is not null && !(checkout && !rule.Enabled && string.IsNullOrWhiteSpace(rule.ParametersJson)))
        {
            try
            {
                using var json = JsonDocument.Parse(rule.ParametersJson);
                Rules.Require(json.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array, "INVALID_RULE_PARAMETERS", "Rule parameters must be a JSON object or array.");
            }
            catch (JsonException) { throw new DomainException("INVALID_RULE_PARAMETERS", "Rule parameters must be valid JSON."); }
        }
        RuleHysteresis.Validate(rule, requireDualThresholds);
        _=RecoverySeconds(rule);
    }
}

/// <summary>AI hazard targets reuse the existing rule, incident catalog and camera-zone ROI.</summary>
public static class HazardRulePolicy
{
    public const string Obstruction = "OBSTRUCTION";
    // Lower bound of the AI-Service contract; the AI rejects the whole camera session below it.
    public const decimal MinObstructionConfidence = 0.05m;

    public static string? Mode(string? code) => code switch
    {
        "SPILL_BROKEN_EQUIPMENT" => "SPILL",
        "PATHWAY_OBSTRUCTION" => Obstruction,
        _ => null
    };

    public static void Validate(MonitoringRule rule, IncidentType type, decimal configurationConfidence)
    {
        Rules.Require(rule.OutcomeType == "INCIDENT" && rule.EventTypeId is null
            && rule.IncidentTypeId == type.IncidentTypeId && rule.IncidentTypeId != Guid.Empty,
            "INVALID_RULE_TARGET", "An incident rule requires only an incident type target.");
        var mode = Mode(type.Code);
        Rules.Require(mode is not null, "HAZARD_TYPE_UNSUPPORTED", "Only Spill and Pathway Obstruction support hazard monitoring.");
        Rules.Require(!rule.Enabled || type.Status == "ACTIVE", "INCIDENT_TYPE_INACTIVE", "Enabled hazard rules require an active incident type.");
        Rules.Require(rule.WarningThreshold is null && rule.CriticalThreshold is null && rule.ThresholdUnit is null,
            "INVALID_HAZARD_THRESHOLDS", "Hazard rules use parameters, not scalar thresholds or units.");
        var validSustain = mode == "SPILL" ? rule.SustainSec is >= 3 and <= 600 : rule.SustainSec is >= 5 and <= 1800;
        Rules.Require(validSustain && rule.ClearDurationSec is >= 1 and <= 600 && rule.CooldownSec >= 0,
            "INVALID_RULE_TIMING", "Spill sustain must be 3–600 seconds; obstruction sustain 5–1800; clear 1–600; cooldown non-negative.");
        var confidence = MinConfidence(rule.ParametersJson, configurationConfidence);
        Rules.Require(mode != Obstruction || confidence >= MinObstructionConfidence, "INVALID_HAZARD_CONFIDENCE",
            FormattableString.Invariant($"Pathway Obstruction needs a minimum confidence of at least {MinObstructionConfidence}; set it on the rule or raise the configuration confidence."));
    }

    // The caller supplies the current configuration confidence; do not persist a duplicate default.
    public static decimal MinConfidence(string? json, decimal configurationConfidence)
    {
        MonitoringPolicy.Confidence(configurationConfidence);
        Rules.Optional(json, 16000, "Rule parameters");
        if (json is null) return configurationConfidence;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            Rules.Require(root.ValueKind == JsonValueKind.Object, "INVALID_RULE_PARAMETERS", "Hazard parameters must be a JSON object.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                Rules.Require(seen.Add(property.Name), "INVALID_RULE_PARAMETERS", "Hazard parameters cannot contain duplicate keys.");
                switch (property.Name)
                {
                    case "minConfidence":
                    case "minBlockRatio":
                        Number(property.Value, 0, 1);
                        break;
                    case "diffThreshold":
                        Number(property.Value, 5, 100);
                        Rules.Require(property.Value.TryGetInt32(out _), "INVALID_RULE_PARAMETERS", "diffThreshold must be an integer between 5 and 100.");
                        break;
                    case "referenceVersion":
                        Rules.Require(property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out var version) && version >= 0,
                            "INVALID_RULE_PARAMETERS", "referenceVersion must be a non-negative 32-bit integer.");
                        break;
                    default:
                        throw new DomainException("INVALID_RULE_PARAMETERS", $"Unsupported hazard parameter: {property.Name}.");
                }
            }
            return root.TryGetProperty("minConfidence", out var confidence) ? confidence.GetDecimal() : configurationConfidence;
        }
        catch (JsonException) { throw new DomainException("INVALID_RULE_PARAMETERS", "Hazard parameters must be valid JSON."); }
    }

    private static void Number(JsonElement value, decimal min, decimal max) =>
        Rules.Require(value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) && number >= min && number <= max,
            "INVALID_RULE_PARAMETERS", $"Hazard parameter must be a number between {min} and {max}.");
}
