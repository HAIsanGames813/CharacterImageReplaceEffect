using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AddShapeEffect.ForVideoEffectChain;
using CharacterImageReplaceEffect.Composition;
using CharacterImageReplaceEffect.Patching;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using Vortice.DCommon;
using Vortice.DXGI;
using Vortice.Mathematics;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Player.Video.Effects;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Project.Items;

namespace CharacterImageReplaceEffect;

internal sealed class CharacterImageReplaceProcessor : IVideoEffectProcessor
{
    readonly IGraphicsDevicesAndContext devices;
    readonly CharacterImageReplace effect;
    readonly VideoEffectChainNode imageEffects;
    readonly DrawingEffect bakeEffects;
    readonly AffineTransform2D imageAlignment;
    readonly ID2D1Image imageAlignmentOutput;
    readonly ColorMatrix imageOpacity;
    readonly ID2D1Image imageOpacityOutput;
    readonly AffineTransform2D outputTransform;
    readonly ID2D1Image output;
    readonly CompositeImageProcessor compositor;
    readonly Flood emptyFlood;
    readonly Crop emptyCrop;
    readonly ID2D1Image emptyImage;
    ID2D1Image? input;
    ID2D1Bitmap? bitmap;
    string? loadedPath;
    ImmutableList<IVideoEffect> currentEffects = [];
    string? cachedMatchText;
    string? cachedTargetText;
    int cachedElementCount;
    readonly List<(int Start, int End)> targetRanges = [];
    public ID2D1Image Output => output;

    public CharacterImageReplaceProcessor(IGraphicsDevicesAndContext devices, CharacterImageReplace effect)
    {
        this.devices = devices;
        this.effect = effect;
        imageEffects = new(devices);
        bakeEffects = new DrawingEffect(devices);
        imageAlignment = new AffineTransform2D(devices.DeviceContext);
        imageAlignmentOutput = imageAlignment.Output;
        imageOpacity = new ColorMatrix(devices.DeviceContext);
        imageOpacity.SetInput(0, imageAlignmentOutput, true);
        imageOpacityOutput = imageOpacity.Output;
        outputTransform = new AffineTransform2D(devices.DeviceContext);
        output = outputTransform.Output;
        compositor = new CompositeImageProcessor(devices, effect.Composer);
        emptyFlood = new Flood(devices.DeviceContext) { Color = Vector4.Zero };
        emptyCrop = new Crop(devices.DeviceContext) { Rectangle = Vector4.Zero };
        using (ID2D1Image floodOutput = emptyFlood.Output)
            emptyCrop.SetInput(0, floodOutput, true);
        emptyImage = emptyCrop.Output;
    }

    public void SetInput(ID2D1Image? input) => this.input = input;

    public DrawDescription Update(EffectDescription d)
    {
        var originalDesc = d.DrawDescription;
        string text = TextStorage.GetText(d);
        var targetRange = FindTargetRange(text, d.InputIndex, effect.TargetCharacter);
        bool match = targetRange.HasValue;
        bool vertical = TextStorage.GetIsVertical(d);
        var layout = effect.GetLayoutState(devices);
        layout.BeginElement(d, d.InputIndex);
        ID2D1Image? elementImage = match ? null : input;
        var elementDesc = originalDesc;
        CharacterLayoutState.Bounds? originalGlyphBounds = null;
        var rangeAdjustment = default(CharacterLayoutState.LayoutAdjustment?);

        if (input is not null)
        {
            var glyph = devices.DeviceContext.GetImageLocalBounds(input);
            originalGlyphBounds = new CharacterLayoutState.Bounds(
                glyph.Left + originalDesc.Draw.X, glyph.Top + originalDesc.Draw.Y,
                glyph.Right + originalDesc.Draw.X, glyph.Bottom + originalDesc.Draw.Y);
        }
        Vector2 priorOffset = originalGlyphBounds is CharacterLayoutState.Bounds gb
            ? layout.GetOffset(d, d.InputIndex, gb)
            : Vector2.Zero;
        var effectiveGlyphBounds = originalGlyphBounds?.Translate(priorOffset);
        if (priorOffset != Vector2.Zero)
            elementDesc = elementDesc with { Draw = elementDesc.Draw + new Vector3(priorOffset, 0) };

        if (match && effectiveGlyphBounds is CharacterLayoutState.Bounds glyphBounds)
        {
            var targetGeometry = layout.AccumulateTargetBounds(d, targetRange!.Value.Start, targetRange.Value.End, d.InputIndex, glyphBounds);
            var rangeBounds = targetGeometry.All;
            bool isRangeEnd = d.InputIndex == targetRange.Value.End - 1;

            if (isRangeEnd && !string.IsNullOrWhiteSpace(effect.ImagePath) && File.Exists(effect.ImagePath))
            {
                EnsureBitmap(effect.ImagePath!);
                if (bitmap is not null)
                {
                    if (currentEffects != effect.Effects)
                    {
                        currentEffects = effect.Effects;
                        imageEffects.UpdateChain(currentEffects);
                    }

                    imageEffects.SetInput(bitmap);
                    var neutral = originalDesc with
                    {
                        Draw = Vector3.Zero,
                        CenterPoint = Vector2.Zero,
                        Zoom = Vector2.One,
                        Rotation = Vector3.Zero,
                        Camera = Matrix4x4.Identity,
                        Opacity = 1.0,
                        Invert = false,
                    };
#if NET11_0_OR_GREATER
                    neutral = neutral with { PerspectiveDistance = null };
#endif
                    DrawDescription afterNestedEffects = imageEffects.UpdateOutput(d, neutral);
                    bakeEffects.SetInput(imageEffects.Output);
                    bakeEffects.Update(d with { DrawDescription = afterNestedEffects });
                    ID2D1Image imageAfterEffects = bakeEffects.Output;

                    var imageBounds = devices.DeviceContext.GetImageLocalBounds(imageAfterEffects);
                    float imageW = Math.Max(1f, imageBounds.Right - imageBounds.Left);
                    float imageH = Math.Max(1f, imageBounds.Bottom - imageBounds.Top);
                    float userScale = (float)(effect.ImageScale.GetValue(d.ItemPosition.Frame, d.ItemDuration.Frame, d.FPS) / 100d);
                    float rangeW = rangeBounds.Right - rangeBounds.Left;
                    float rangeH = rangeBounds.Bottom - rangeBounds.Top;
                    // Fit all of the processed image inside both dimensions of the original target range.
                    float baseFit = Math.Min(rangeW / imageW, rangeH / imageH);
                    float fit = baseFit * userScale;
                    float offsetX = (float)effect.OffsetX.GetValue(d.ItemPosition.Frame, d.ItemDuration.Frame, d.FPS);
                    float offsetY = (float)effect.OffsetY.GetValue(d.ItemPosition.Frame, d.ItemDuration.Frame, d.FPS);
                    Vector2 anchor = GetAlignmentPoint(TextStorage.GetBasePoint(d));
                    Vector2 targetAnchor = new(rangeBounds.Left + rangeW * anchor.X, rangeBounds.Top + rangeH * anchor.Y);
                    Vector2 imageAnchor = new(
                        imageBounds.Left + imageW * anchor.X,
                        imageBounds.Top + imageH * anchor.Y);
                    Vector2 pivot = imageAnchor + new Vector2(
                        (float)effect.CenterX.GetValue(d.ItemPosition.Frame, d.ItemDuration.Frame, d.FPS),
                        (float)effect.CenterY.GetValue(d.ItemPosition.Frame, d.ItemDuration.Frame, d.FPS));
                    float rotation = (float)effect.Rotation.GetValue(d.ItemPosition.Frame, d.ItemDuration.Frame, d.FPS) * MathF.PI / 180f;
                    Matrix3x2 imageTransform = CreateImageTransform(pivot, targetAnchor + new Vector2(offsetX, offsetY) - new Vector2(elementDesc.Draw.X, elementDesc.Draw.Y), fit, rotation);
                    float adjustFit = effect.ReflectScaleInAutoAdjust ? fit : baseFit;
                    float adjustRotation = effect.ReflectRotationInAutoAdjust ? rotation : 0f;
                    Matrix3x2 layoutTransform = CreateImageTransform(pivot, targetAnchor - new Vector2(elementDesc.Draw.X, elementDesc.Draw.Y), adjustFit, adjustRotation);
                    imageAlignment.SetInput(0, imageAfterEffects, true);
                    imageOpacity.SetInput(0, imageAlignmentOutput, true);
                    imageAlignment.TransformMatrix = imageTransform;
                    float opacity = Math.Clamp((float)effect.Opacity.GetValue(d.ItemPosition.Frame, d.ItemDuration.Frame, d.FPS) / 100f, 0f, 1f);
                    imageOpacity.Matrix = new Matrix5x4 { M11 = 1f, M22 = 1f, M33 = 1f, M44 = opacity };
                    elementImage = imageOpacityOutput;

                    var sourceBounds = new CharacterLayoutState.Bounds(imageBounds.Left, imageBounds.Top, imageBounds.Right, imageBounds.Bottom);
                    var localLayoutBounds = TransformBounds(sourceBounds, layoutTransform);
                    var imageArea = localLayoutBounds.Translate(new Vector2(elementDesc.Draw.X, elementDesc.Draw.Y));
                    float imageFlowMin = vertical ? imageArea.Top : imageArea.Left;
                    float imageFlowMax = vertical ? imageArea.Bottom : imageArea.Right;
                    float imageLineMin = vertical ? -imageArea.Right : imageArea.Top;
                    float imageLineMax = vertical ? -imageArea.Left : imageArea.Bottom;
                    float leadingFlowMin = vertical ? targetGeometry.First.Top : targetGeometry.First.Left;
                    float trailingFlowMax = vertical ? targetGeometry.Last.Bottom : targetGeometry.Last.Right;
                    float leadingLineMin = vertical ? -targetGeometry.First.Right : targetGeometry.First.Top;
                    float trailingLineMax = vertical ? -targetGeometry.Last.Left : targetGeometry.Last.Bottom;
                    rangeAdjustment = new CharacterLayoutState.LayoutAdjustment(
                        targetRange.Value.Start, targetRange.Value.End, rangeBounds, vertical,
                        imageFlowMin - leadingFlowMin, imageFlowMax - trailingFlowMax,
                        imageLineMin - leadingLineMin, imageLineMax - trailingLineMax)
                    {
                        LeadingLine = targetGeometry.First,
                        TrailingLine = targetGeometry.Last,
                        MinimumLineDistance = TextStorage.GetLineAdvance(d),
                    };
                    if (effect.ShiftFollowingCharacters)
                        layout.AddAdjustment(d, rangeAdjustment.Value);
                }
            }
        }

        if (effect.RecomposeCharacters)
        {
            compositor.SetLayoutMetadata(d.InputIndex, effectiveGlyphBounds ?? default);
            if (effect.ShiftFollowingCharacters && rangeAdjustment.HasValue)
                compositor.SetPendingAdjustment(rangeAdjustment.Value);
            compositor.SetInput(elementImage);
            var compositeDesc = compositor.Update(d with { DrawDescription = elementDesc });
            outputTransform.SetInput(0, compositor.Output, true);
            return compositeDesc;
        }

        compositor.ClearInput();
        outputTransform.SetInput(0, elementImage ?? emptyImage, true);
        return elementDesc;
    }

    static Vector2 GetAlignmentPoint(BasePoint point) => point switch
    {
        BasePoint.LeftTop => new(0, 0), BasePoint.CenterTop => new(0.5f, 0), BasePoint.RightTop => new(1, 0),
        BasePoint.LeftCenter => new(0, 0.5f), BasePoint.CenterCenter => new(0.5f, 0.5f), BasePoint.RightCenter => new(1, 0.5f),
        BasePoint.LeftBottom => new(0, 1), BasePoint.CenterBottom => new(0.5f, 1), BasePoint.RightBottom => new(1, 1),
        BasePoint.VTopRight => new(1, 0), BasePoint.VCenterRight => new(1, 0.5f), BasePoint.VBottomRight => new(1, 1),
        BasePoint.VTopCenter => new(0.5f, 0), BasePoint.VCenterCenter => new(0.5f, 0.5f), BasePoint.VBottomCenter => new(0.5f, 1),
        BasePoint.VTopLeft => new(0, 0), BasePoint.VCenterLeft => new(0, 0.5f), BasePoint.VBottomLeft => new(0, 1),
        _ => new(0.5f, 0.5f),
    };

    static Matrix3x2 CreateImageTransform(Vector2 pivot, Vector2 targetAnchor, float scale, float rotation)
    {
        Matrix3x2 scaleAndRotate = Matrix3x2.CreateScale(scale)
            * Matrix3x2.CreateRotation(rotation, pivot * scale);
        // The alignment anchor itself is the rotation pivot's target. Re-anchoring the
        // imageAnchor here would cancel out CenterX/CenterY and make the pivot ineffective.
        Vector2 mappedPivot = Vector2.Transform(pivot, scaleAndRotate);
        return scaleAndRotate * Matrix3x2.CreateTranslation(targetAnchor - mappedPivot);
    }

    static CharacterLayoutState.Bounds TransformBounds(CharacterLayoutState.Bounds bounds, Matrix3x2 transform)
    {
        Vector2 p1 = Vector2.Transform(new Vector2(bounds.Left, bounds.Top), transform);
        Vector2 p2 = Vector2.Transform(new Vector2(bounds.Right, bounds.Top), transform);
        Vector2 p3 = Vector2.Transform(new Vector2(bounds.Right, bounds.Bottom), transform);
        Vector2 p4 = Vector2.Transform(new Vector2(bounds.Left, bounds.Bottom), transform);
        return new CharacterLayoutState.Bounds(
            Math.Min(Math.Min(p1.X, p2.X), Math.Min(p3.X, p4.X)),
            Math.Min(Math.Min(p1.Y, p2.Y), Math.Min(p3.Y, p4.Y)),
            Math.Max(Math.Max(p1.X, p2.X), Math.Max(p3.X, p4.X)),
            Math.Max(Math.Max(p1.Y, p2.Y), Math.Max(p3.Y, p4.Y)));
    }

    (int Start, int End)? FindTargetRange(string text, int elementIndex, string targetText)
    {
        if (!string.Equals(text, cachedMatchText, StringComparison.Ordinal)
            || !string.Equals(targetText, cachedTargetText, StringComparison.Ordinal))
        {
            cachedMatchText = text;
            cachedTargetText = targetText;
            targetRanges.Clear();
            string oneLine = (text ?? string.Empty).Replace("\r\n", "").Replace("\r", "").Replace("\n", "");
            int[] starts = StringInfo.ParseCombiningCharacters(oneLine);
            cachedElementCount = starts.Length;

            if (!string.IsNullOrEmpty(targetText))
            {
                foreach (string token in targetText.Split([",", "\r\n", "\n", "\r"], StringSplitOptions.RemoveEmptyEntries))
                {
                    int searchFrom = 0;
                    while (searchFrom <= oneLine.Length - token.Length)
                    {
                        int codeStart = oneLine.IndexOf(token, searchFrom, StringComparison.Ordinal);
                        if (codeStart < 0) break;
                        int startElement = CodeUnitToElement(starts, codeStart);
                        int endElement = CodeUnitToElement(starts, codeStart + token.Length - 1) + 1;
                        targetRanges.Add((startElement, endElement));
                        searchFrom = codeStart + Math.Max(1, token.Length);
                    }
                }
            }
        }

        if (elementIndex < 0 || elementIndex >= cachedElementCount) return null;
        foreach (var range in targetRanges)
            if (range.Start <= elementIndex && elementIndex < range.End) return range;
        return null;
    }

    static int CodeUnitToElement(int[] starts, int codeUnit)
    {
        int i = Array.BinarySearch(starts, codeUnit);
        return i >= 0 ? i : Math.Max(0, ~i - 1);
    }

    void EnsureBitmap(string path)
    {
        if (loadedPath == path && bitmap is not null) return;
        imageOpacity.SetInput(0, null, true);
        imageAlignment.SetInput(0, null, true);
        bitmap?.Dispose(); bitmap = null; loadedPath = path;
        try
        {
            using var stream = File.OpenRead(path);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var converted = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
            int width = converted.PixelWidth, height = converted.PixelHeight, stride = width * 4;
            byte[] pixels = new byte[stride * height]; converted.CopyPixels(pixels, stride, 0);
            var props = new BitmapProperties(new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied));
            var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try { bitmap = devices.DeviceContext.CreateBitmap(new SizeI(width, height), pin.AddrOfPinnedObject(), stride, props); }
            finally { pin.Free(); }
        }
        catch { bitmap = null; }
    }

    public void ClearInput()
    {
        input = null;
        outputTransform.SetInput(0, null, true);
        imageOpacity.SetInput(0, null, true);
        imageAlignment.SetInput(0, null, true);
        bakeEffects.ClearInput();
        imageEffects.ClearInput();
        compositor.ClearInput();
        emptyCrop.SetInput(0, null, true);
    }

    public void Dispose()
    {
        ClearInput();
        bitmap?.Dispose();
        compositor.Dispose();
        output.Dispose();
        imageOpacityOutput.Dispose();
        imageAlignmentOutput.Dispose();
        outputTransform.Dispose();
        imageOpacity.Dispose();
        emptyImage.Dispose();
        emptyCrop.Dispose();
        emptyFlood.Dispose();
        imageAlignment.Dispose();
        bakeEffects.Dispose();
        imageEffects.Dispose();
    }
}
