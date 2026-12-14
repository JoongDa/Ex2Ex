namespace GameHelper.Plugin;

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

// One render-thread value. Hits never extend its deadline. Skipping a frame
// (for example, closing the panel) requires a new read on the next request.
internal sealed class FrameMemo<TKey, TValue>(int lifetimeMs) where TValue : class
{
    private TKey key = default!;
    private TValue? value;
    private long deadline;
    private int lastFrame;

    internal bool TryGet(TKey current, int frame, long now, [NotNullWhen(true)] out TValue? result)
    {
        if (value != null && now < deadline && (uint)(frame - lastFrame) <= 1 &&
            EqualityComparer<TKey>.Default.Equals(current, key))
        {
            lastFrame = frame;
            result = value;
            return true;
        }

        value = result = null;
        return false;
    }

    internal void Store(TKey current, int frame, long now, TValue result)
    {
        key = current;
        lastFrame = frame;
        deadline = now + lifetimeMs;
        value = result;
    }

    internal void Clear() => value = null;
}
