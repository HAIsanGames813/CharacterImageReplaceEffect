using System.Numerics;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Player.Video;
using CharacterImageReplaceEffect.Patching;

namespace CharacterImageReplaceEffect.Composition;

/// <summary>
/// 同一アイテム（同一 IGraphicsDevicesAndContext）内で分割された複数要素（文字分割など）を
/// 1フレームごとに逐次合成し、先行要素をミュートして最後の要素から1枚の合成画像として出力するためのセッション。
/// </summary>
internal sealed class CompositeSession
{
    private readonly List<CompositeImageProcessor> entries = new();
    private readonly HashSet<CompositeImageProcessor> entrySet = new();
    private CompositeImageProcessor? lastActiveProcessor;
    private int lastTimelineFrame = int.MinValue;
    private TimelineSourceUsage lastUsage = (TimelineSourceUsage)(-1);
    private int lastInputIndex = int.MinValue;

    public void RegisterAndMutePrevious(CompositeImageProcessor processor, EffectDescription effectDescription)
    {
        bool isNewPass =
            entries.Count == 0
            || effectDescription.TimelinePosition.Frame != lastTimelineFrame
            || effectDescription.Usage != lastUsage
            || effectDescription.InputIndex <= lastInputIndex
            || entrySet.Contains(processor);

        if (isNewPass)
        {
            foreach (var previous in entries)
            {
                previous.Mute();
                previous.ResetLayoutOffset();
            }
            entries.Clear();
            entrySet.Clear();
            lastActiveProcessor = null;
            processor.ResetLayoutOffset();
        }
        else if (lastActiveProcessor != null && !ReferenceEquals(lastActiveProcessor, processor))
        {
            lastActiveProcessor.Mute();
        }

        entries.Add(processor);
        entrySet.Add(processor);
        lastActiveProcessor = processor;
        lastTimelineFrame = effectDescription.TimelinePosition.Frame;
        lastUsage = effectDescription.Usage;
        lastInputIndex = effectDescription.InputIndex;
    }

    public void ApplyLayoutAdjustment(CharacterLayoutState.LayoutAdjustment adjustment)
    {
        foreach (var entry in entries)
        {
            if (entry.TextInputIndex == adjustment.Start || (entry.TextInputIndex >= adjustment.Start && entry.TextInputIndex < adjustment.End))
                continue;
            Vector2 offset = adjustment.GetOffset(entry.TextInputIndex, entry.TextBounds);
            if (offset != Vector2.Zero)
                entry.AddLayoutOffset(offset);
        }
    }

    public ID2D1CommandList? BuildCompositeCommandList(ID2D1DeviceContext6 deviceContext)
    {
        bool hasAnyDrawable = false;
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].HasDrawableContent)
            {
                hasAnyDrawable = true;
                break;
            }
        }

        if (!hasAnyDrawable)
        {
            return null;
        }

        ID2D1CommandList commandList = deviceContext.CreateCommandList();
        ID2D1Image? prevTarget = deviceContext.Target;
        Matrix3x2 prevTransform = deviceContext.Transform;

        try
        {
            deviceContext.Target = commandList;
            deviceContext.Transform = Matrix3x2.Identity;
            deviceContext.BeginDraw();

            for (int i = 0; i < entries.Count; i++)
            {
                CompositeImageProcessor entry = entries[i];
                if (entry.HasDrawableContent && entry.TransformedOutput is ID2D1Image image)
                {
                    deviceContext.DrawImage(image);
                }
            }

            deviceContext.EndDraw();
            commandList.Close();
            return commandList;
        }
        catch
        {
            commandList.Dispose();
            throw;
        }
        finally
        {
            deviceContext.Target = prevTarget;
            deviceContext.Transform = prevTransform;
            prevTarget?.Dispose();
        }
    }

    public void Unregister(CompositeImageProcessor processor)
    {
        entries.Remove(processor);
        entrySet.Remove(processor);
        if (ReferenceEquals(lastActiveProcessor, processor))
        {
            lastActiveProcessor = null;
        }
    }
}

