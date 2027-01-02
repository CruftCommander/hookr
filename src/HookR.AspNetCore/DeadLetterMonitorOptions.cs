namespace HookR.AspNetCore;

/// <summary>When dead letters raise the alarm (card P-21). Bound from <c>HookR:DeadLetters</c>.</summary>
internal sealed class DeadLetterMonitorOptions
{
    public const string SectionName = "HookR:DeadLetters";

    /// <summary>The most dead letters that raise no alarm. At zero, the first one raises it.</summary>
    public int AlarmThreshold { get; set; }
}
