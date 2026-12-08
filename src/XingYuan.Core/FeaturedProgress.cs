using System;
using System.Collections.Generic;
using System.Linq;
namespace MapApp;
public sealed class FeaturedProgress
{
    public string? Undo { get; set; }
    public long? AddedMark { get; set; }
    public bool Started { get; set; }
    public int Version { get; set; } = 1;
    public long? Current { get; set; } = 7649;
    public HashSet<long> Done { get; set; } = new();
    public HashSet<long> Later { get; set; } = new();
    public static readonly long[] Order = {7649,7743,8242,7703,7847,8197,8352};
    public void Advance(bool complete)
    {
        if (Current is not long id) return;
        if (complete) { Done.Add(id); Later.Remove(id); } else Later.Add(id);
        Current = Order.Cast<long?>().FirstOrDefault(x => !Done.Contains(x!.Value) && !Later.Contains(x.Value))
            ?? Order.Cast<long?>().FirstOrDefault(x => !Done.Contains(x!.Value));
    }
}
