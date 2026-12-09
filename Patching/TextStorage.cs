using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Project.Items;
using System.Numerics;

namespace CharacterImageReplaceEffect.Patching;

internal static class TextStorage
{
    readonly record struct ItemKey(Guid SceneId, TimelineSourceUsage Usage, int Layer, int StartFrame, int Length)
    {
        public static ItemKey From(TimelineItemSourceDescription d) => new(
            d.SceneId, d.Usage, d.Layer,
            d.TimelinePosition.Frame - d.ItemPosition.Frame,
            d.ItemDuration.Frame);
        public static ItemKey From(EffectDescription d) => new(
            d.SceneId, d.Usage, d.Layer,
            d.TimelinePosition.Frame - d.ItemPosition.Frame,
            d.ItemDuration.Frame);
    }

    sealed class Slot
    {
        public ItemKey Key;
        public string Text = string.Empty;
        public BasePoint BasePoint = BasePoint.CenterCenter;
        public float LineAdvance;
    }
    [ThreadStatic] static Slot? slot;

    public static void SetText(TimelineItemSourceDescription description, TextItem? item)
    {
        slot ??= new Slot();
        slot.Key = ItemKey.From(description);
        slot.Text = item?.Text ?? string.Empty;
        slot.BasePoint = item?.BasePoint ?? BasePoint.CenterCenter;
        slot.LineAdvance = item is null ? 0f : (float)(item.FontSize.GetValue(description.ItemPosition.Frame, description.ItemDuration.Frame, description.FPS)
            * item.LineHeight2.GetValue(description.ItemPosition.Frame, description.ItemDuration.Frame, description.FPS) / 100d);
    }

    public static string GetText(EffectDescription description)
    {
        if (slot is null || slot.Key != ItemKey.From(description)) return string.Empty;
        return slot.Text;
    }

    public static bool GetIsVertical(EffectDescription description)
        => GetBasePoint(description) >= BasePoint.VTopRight;

    public static BasePoint GetBasePoint(EffectDescription description)
        => slot is not null && slot.Key == ItemKey.From(description) ? slot.BasePoint : BasePoint.CenterCenter;

    public static float GetLineAdvance(EffectDescription description)
        => slot is not null && slot.Key == ItemKey.From(description) ? slot.LineAdvance : 0f;

}

internal sealed class CharacterLayoutState
{
    internal readonly record struct Bounds(float Left, float Top, float Right, float Bottom)
    {
        public Bounds Include(Bounds other) => new(
            Math.Min(Left, other.Left), Math.Min(Top, other.Top),
            Math.Max(Right, other.Right), Math.Max(Bottom, other.Bottom));
        public Bounds Translate(Vector2 offset) => new(Left + offset.X, Top + offset.Y, Right + offset.X, Bottom + offset.Y);
    }
    internal readonly record struct LayoutAdjustment(int Start, int End, Bounds Range, bool IsVertical, float BeforeFlow, float AfterFlow, float BeforeLine, float AfterLine)
    {
        public Bounds LeadingLine { get; init; }
        public Bounds TrailingLine { get; init; }
        public float MinimumLineDistance { get; init; }

        public Vector2 GetOffset(int index, Bounds bounds)
        {
            if (Start <= index && index < End) return Vector2.Zero;
            float boundsLineMin = IsVertical ? -bounds.Right : bounds.Top;
            float boundsLineMax = IsVertical ? -bounds.Left : bounds.Bottom;
            float boundsLineCenter = (boundsLineMin + boundsLineMax) * 0.5f;
            float leadingCenter = IsVertical ? (-LeadingLine.Right - LeadingLine.Left) * 0.5f : (LeadingLine.Top + LeadingLine.Bottom) * 0.5f;
            float trailingCenter = IsVertical ? (-TrailingLine.Right - TrailingLine.Left) * 0.5f : (TrailingLine.Top + TrailingLine.Bottom) * 0.5f;
            Bounds referenceLine = Math.Abs(boundsLineCenter - leadingCenter) <= Math.Abs(boundsLineCenter - trailingCenter) ? LeadingLine : TrailingLine;
            float referenceLineMin = IsVertical ? -referenceLine.Right : referenceLine.Top;
            float referenceLineMax = IsVertical ? -referenceLine.Left : referenceLine.Bottom;
            float rangeLineCenter = (referenceLineMin + referenceLineMax) * 0.5f;
            float sameLineTolerance = Math.Max(2f, Math.Min(referenceLineMax - referenceLineMin, boundsLineMax - boundsLineMin) * 0.45f);
            bool sameLine = Math.Abs(boundsLineCenter - rangeLineCenter) <= sameLineTolerance;
            if (sameLine)
            {
                float flow = index < Start ? BeforeFlow : AfterFlow;
                return IsVertical ? new Vector2(0, flow) : new Vector2(flow, 0);
            }
            bool beforeImage = boundsLineCenter < rangeLineCenter;
            float lineShift = beforeImage ? BeforeLine : AfterLine;
            float side = Math.Sign(boundsLineCenter - rangeLineCenter);
            float distance = Math.Abs(boundsLineCenter - rangeLineCenter);
            float minGap = MinimumLineDistance;
            if (lineShift * side < 0)
            {
                // Never pull another row/column inward past the text item's natural line advance.
                if (distance <= minGap) lineShift = 0;
                else lineShift = side > 0 ? Math.Max(lineShift, minGap - distance) : Math.Min(lineShift, distance - minGap);
            }
            if (beforeImage || boundsLineCenter > rangeLineCenter)
                return IsVertical ? new Vector2(-lineShift, 0) : new Vector2(0, lineShift);
            return Vector2.Zero;
        }
    }
    readonly record struct ItemKey(Guid SceneId, TimelineSourceUsage Usage, int Layer, int StartFrame, int Length)
    {
        public static ItemKey From(EffectDescription d) => new(
            d.SceneId, d.Usage, d.Layer,
            d.TimelinePosition.Frame - d.ItemPosition.Frame,
            d.ItemDuration.Frame);
    }
    sealed class Pass
    {
        public int Frame = int.MinValue;
        public int LastIndex = int.MinValue;
        public readonly Dictionary<(int Start, int End), RangeBoundsAccumulator> TargetBounds = new();
        public readonly List<LayoutAdjustment> Adjustments = new();
    }
    sealed class RangeBoundsAccumulator
    {
        public bool HasAny;
        public bool HasFirst;
        public bool HasLast;
        public Bounds All;
        public Bounds First;
        public Bounds Last;
        public void Add(int index, int start, int end, Bounds bounds)
        {
            All = HasAny ? All.Include(bounds) : bounds;
            HasAny = true;
            if (index == start) { First = bounds; HasFirst = true; }
            if (index == end - 1) { Last = bounds; HasLast = true; }
        }
    }
    readonly Dictionary<ItemKey, Pass> passes = new();

    public void BeginElement(EffectDescription description, int index)
    {
        lock (passes)
        {
            var key = ItemKey.From(description);
            if (!passes.TryGetValue(key, out var pass)) passes[key] = pass = new Pass();
            int frame = description.TimelinePosition.Frame;
            if (pass.Frame != frame || index <= pass.LastIndex)
            {
                pass.TargetBounds.Clear();
                pass.Adjustments.Clear();
                pass.Frame = frame;
            }
            pass.LastIndex = index;
        }
    }

    public (Bounds All, Bounds First, Bounds Last) AccumulateTargetBounds(EffectDescription description, int start, int end, int index, Bounds bounds)
    {
        lock (passes)
        {
            var key = ItemKey.From(description);
            if (!passes.TryGetValue(key, out var pass)) passes[key] = pass = new Pass();
            var range = (start, end);
            if (!pass.TargetBounds.TryGetValue(range, out var accumulator))
                pass.TargetBounds[range] = accumulator = new RangeBoundsAccumulator();
            accumulator.Add(index, start, end, bounds);
            Bounds first = accumulator.HasFirst ? accumulator.First : accumulator.All;
            Bounds last = accumulator.HasLast ? accumulator.Last : accumulator.All;
            return (accumulator.All, first, last);
        }
    }

    public void AddAdjustment(EffectDescription description, LayoutAdjustment adjustment)
    {
        lock (passes)
        {
            var key = ItemKey.From(description);
            if (!passes.TryGetValue(key, out var pass)) passes[key] = pass = new Pass();
            pass.Adjustments.Add(adjustment);
        }
    }

    public Vector2 GetOffset(EffectDescription description, int index, Bounds bounds)
    {
        lock (passes)
        {
            var key = ItemKey.From(description);
            if (!passes.TryGetValue(key, out var pass)) return Vector2.Zero;
            Vector2 offset = Vector2.Zero;
            foreach (var adjustment in pass.Adjustments)
            {
                Vector2 delta = adjustment.GetOffset(index, bounds.Translate(offset));
                offset += delta;
            }
            return offset;
        }
    }
}
