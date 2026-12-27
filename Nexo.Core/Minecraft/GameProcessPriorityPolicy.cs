using System.Diagnostics;

namespace Nexo.Core.Minecraft;

public static class GameProcessPriorityPolicy
{
    public static ProcessPriorityClass Resolve(string? value)
    {
        if (Enum.TryParse<ProcessPriorityClass>(value, ignoreCase: true, out var priority)
            && Enum.IsDefined(priority))
            return priority;

        return ProcessPriorityClass.Normal;
    }
}
