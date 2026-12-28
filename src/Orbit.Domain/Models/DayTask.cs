namespace Orbit.Domain.Models;

/// <summary>One open thing of the day. <paramref name="Group"/> is the path of the groups that hold it, the outer one first.</summary>
public sealed record DayTask(string Title, string? Group = null, TimeOnly? Time = null, bool IsLate = false);
