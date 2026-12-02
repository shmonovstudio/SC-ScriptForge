using System.Text.Json.Serialization;

namespace SC.ScriptForge.Models;

public sealed class ExecutionPolicySnapshot
{
    public string Effective { get; set; } = "Undefined";
    [JsonRequired]
    public string MachinePolicy { get; set; } = "Undefined";
    [JsonRequired]
    public string UserPolicy { get; set; } = "Undefined";
    public string Process { get; set; } = "Undefined";
    public string CurrentUser { get; set; } = "Undefined";
    public string LocalMachine { get; set; } = "Undefined";
    public bool IsManaged => Defined(MachinePolicy) || Defined(UserPolicy);
    public bool DisallowsScripts => string.Equals(Effective, "Restricted", StringComparison.OrdinalIgnoreCase);
    public bool RequiresSignature => string.Equals(Effective, "AllSigned", StringComparison.OrdinalIgnoreCase);
    public bool HasProcessPolicy => Defined(Process);
    private static bool Defined(string? value) => !string.IsNullOrEmpty(value) && !value.Equals("Undefined", StringComparison.OrdinalIgnoreCase);
    public string Summary => IsManaged ? L($"Управляется организацией · {Effective}", $"Managed by your organization · {Effective}") : L($"Действующая политика: {Effective}", $"Effective policy: {Effective}");
}
