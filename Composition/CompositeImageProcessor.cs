using System.Numerics;
using SharpGen.Runtime;
using Vortice;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using Vortice.Mathematics;
using CharacterImageReplaceEffect.Patching;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Player.Video.Effects;

namespace CharacterImageReplaceEffect.Composition;

internal sealed class CompositeImageProcessor : VideoEffectProcessorBase
{
    private const float MaxSafeCropExtent = 16384f;
    private static readonly Vector4 UnboundedCropRect = new(
        float.NegativeInfinity,
        float.NegativeInfinity,
        float.PositiveInfinity,
        float.PositiveInfinity);

    private readonly IGraphicsDevicesAndContext devices;
    private readonly CharacterReplaceComposer item;
    private readonly CompositeSession session;

    // 入力要素の DrawDescription 焼き込み用パイプライン
    private AffineTransform2D zoomEffect = null!;
    private Crop cropEffect = null!;
    private Transform3D renderEffect = null!;
    private ColorMatrix opacityEffect = null!;
    private AffineTransform2D layoutOffsetEffect = null!;
    private ID2D1Image zoomOutput = null!;
    private ID2D1Image renderOutput = null!;
    private ID2D1Image transformedOutput = null!;

    // 空（透明・0サイズ）画像生成用
    private Flood emptyFlood = null!;
    private Crop emptyCrop = null!;
    private ID2D1Image emptyImage = null!;

    // 合成結果出力ノード（後続エフェクトへの出力ポインタを固定しつつ、ミュート時に空画像へ差し替える）
    private AffineTransform2D outputTransform = null!;
    private ID2D1CommandList? activeCommandList;

    private bool isFirstUpdate = true;
    private bool isEmpty = true;
    private bool isMuted;
    private Vector3 lastDraw;
    private Vector2 lastZoom;
    private Vector3 lastRotation;
    private Matrix4x4 lastCamera;
    private Vector2 lastCenterPoint;
    private AffineTransform2DInterpolationMode lastInterp2D;
    private Transform3DInterpolationMode lastInterp3D;
    private double lastOpacity = -1.0;
    private bool lastInvert;
    private Vector2 layoutOffset;
    private int textInputIndex;
    private CharacterLayoutState.Bounds textBounds;
    private CharacterLayoutState.LayoutAdjustment? pendingAdjustment;

    internal bool HasDrawableContent => !isEmpty && input != null;

    internal ID2D1Image? TransformedOutput => HasDrawableContent ? transformedOutput : null;

    internal int TextInputIndex => textInputIndex;
    internal CharacterLayoutState.Bounds TextBounds => textBounds;

    internal void SetLayoutMetadata(int inputIndex, CharacterLayoutState.Bounds bounds)
    {
        textInputIndex = inputIndex;
        textBounds = bounds;
    }

    internal void SetPendingAdjustment(CharacterLayoutState.LayoutAdjustment adjustment) => pendingAdjustment = adjustment;

    internal void AddLayoutOffset(Vector2 offset)
    {
        layoutOffset += offset;
        textBounds = textBounds.Translate(offset);
        if (layoutOffsetEffect != null)
            layoutOffsetEffect.TransformMatrix = Matrix3x2.CreateTranslation(layoutOffset);
    }

    internal void ResetLayoutOffset()
    {
        layoutOffset = Vector2.Zero;
        if (layoutOffsetEffect != null)
            layoutOffsetEffect.TransformMatrix = Matrix3x2.Identity;
    }

    public CompositeImageProcessor(IGraphicsDevicesAndContext devices, CharacterReplaceComposer item)
        : base(devices)
    {
        this.devices = devices;
        this.item = item;
        this.session = item.GetOrCreateSession(devices);
    }

    protected override ID2D1Image? CreateEffect(IGraphicsDevicesAndContext devices)
    {
        ID2D1DeviceContext6 dc = devices.DeviceContext;

        // 空画像 (0x0 完全透明)
        emptyFlood = new Flood(dc)
        {
            Color = Vector4.Zero,
        };
        disposer.Collect(emptyFlood);

        emptyCrop = new Crop(dc)
        {
            Rectangle = Vector4.Zero,
        };
        disposer.Collect(emptyCrop);
        using (ID2D1Image floodOut = emptyFlood.Output)
        {
            emptyCrop.SetInput(0, floodOut, true);
        }
        emptyImage = emptyCrop.Output;
        disposer.Collect(emptyImage);

        // 入力要素の変換パイプライン (YMM4 の DrawingEffect / DrawLazyEffectEffect と同等の順序)
        zoomEffect = new AffineTransform2D(dc);
        disposer.Collect(zoomEffect);

        cropEffect = new Crop(dc)
        {
            Rectangle = UnboundedCropRect,
        };
        disposer.Collect(cropEffect);

        renderEffect = new Transform3D(dc);
        disposer.Collect(renderEffect);

        opacityEffect = new ColorMatrix(dc);
        disposer.Collect(opacityEffect);
        layoutOffsetEffect = new AffineTransform2D(dc);
        disposer.Collect(layoutOffsetEffect);

        zoomOutput = zoomEffect.Output;
        disposer.Collect(zoomOutput);
        cropEffect.SetInput(0, zoomOutput, true);

        using (ID2D1Image cropOut = cropEffect.Output)
        {
            renderEffect.SetInput(0, cropOut, true);
        }

        renderOutput = renderEffect.Output;
        disposer.Collect(renderOutput);
        opacityEffect.SetInput(0, renderOutput, true);

        using (ID2D1Image opacityOutput = opacityEffect.Output)
            layoutOffsetEffect.SetInput(0, opacityOutput, true);
        transformedOutput = layoutOffsetEffect.Output;
        disposer.Collect(transformedOutput);

        // 出力ノード（後続エフェクトへ渡す ID2D1Image は常にここから出力する）
        outputTransform = new AffineTransform2D(dc);
        disposer.Collect(outputTransform);
        outputTransform.SetInput(0, emptyImage, true);

        ID2D1Image finalOutput = outputTransform.Output;
        disposer.Collect(finalOutput);
        return finalOutput;
    }

    protected override void setInput(ID2D1Image? input)
    {
        zoomEffect?.SetInput(0, input ?? emptyImage, true);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            session?.Unregister(this);
        }
        base.Dispose(disposing);
    }

    protected override void ClearEffectChain()
    {
        session?.Unregister(this);

        if (outputTransform != null)
        {
            outputTransform.SetInput(0, null, true);
        }
        if (activeCommandList != null)
        {
            disposer.RemoveAndDispose(ref activeCommandList);
        }
        zoomEffect?.SetInput(0, null, true);
        cropEffect?.SetInput(0, null, true);
        renderEffect?.SetInput(0, null, true);
        opacityEffect?.SetInput(0, null, true);
        layoutOffsetEffect?.SetInput(0, null, true);
        emptyCrop?.SetInput(0, null, true);
    }

    internal void Mute()
    {
        if (isMuted)
        {
            return;
        }
        isMuted = true;

        outputTransform?.SetInput(0, emptyImage, true);
        if (outputTransform != null)
        {
            outputTransform.TransformMatrix = Matrix3x2.Identity;
        }
        if (activeCommandList != null)
        {
            disposer.RemoveAndDispose(ref activeCommandList);
        }
    }

    public override DrawDescription Update(EffectDescription effectDescription)
    {
        ID2D1DeviceContext6 dc = devices.DeviceContext;
        DrawDescription desc = effectDescription.DrawDescription;
#if NET11_0_OR_GREATER
        desc = CameraFinalizer.Apply(desc);
#endif

        // 1. この分割要素自身の DrawDescription を変換パイプラインに反映
        UpdateElementTransform(dc, desc);

        // 2. 同一フレーム内のセッションに登録し、先行要素をミュート
        isMuted = false;
        session.RegisterAndMutePrevious(this, effectDescription);
        if (pendingAdjustment is CharacterLayoutState.LayoutAdjustment adjustment)
        {
            session.ApplyLayoutAdjustment(adjustment);
            pendingAdjustment = null;
        }

        bool isFinalInput = effectDescription.InputCount <= 1
            || effectDescription.InputIndex >= effectDescription.InputCount - 1;
        if (!isFinalInput)
        {
            if (activeCommandList != null)
            {
                outputTransform.SetInput(0, emptyImage, true);
                disposer.RemoveAndDispose(ref activeCommandList);
            }
            outputTransform.SetInput(0, emptyImage, true);
            outputTransform.TransformMatrix = Matrix3x2.Identity;
            return desc;
        }

        // 3. 現時点までに揃った全要素を 1 枚の CommandList に合成
        if (activeCommandList != null)
        {
            outputTransform.SetInput(0, emptyImage, true);
            disposer.RemoveAndDispose(ref activeCommandList);
        }

        activeCommandList = session.BuildCompositeCommandList(dc);
        if (activeCommandList != null)
        {
            disposer.Collect(activeCommandList);
        }

        // 4. 中心位置モードに応じて出力オフセットと返す DrawDescription を計算
        Vector2 centerOffset = Vector2.Zero;
        if (activeCommandList != null)
        {
            if (true)
            {
                centerOffset = ComputeSafeImageCenter(dc, activeCommandList);
            }
            outputTransform.SetInput(0, activeCommandList, true);
            outputTransform.TransformMatrix = Matrix3x2.CreateTranslation(-centerOffset);
        }
        else
        {
            outputTransform.SetInput(0, emptyImage, true);
            outputTransform.TransformMatrix = Matrix3x2.Identity;
        }

        return desc with
        {
            Draw = new Vector3(centerOffset, 0f),
            CenterPoint = Vector2.Zero,
            Zoom = Vector2.One,
            Rotation = Vector3.Zero,
            Camera = Matrix4x4.Identity,
            Opacity = 1.0,
            Invert = false,
#if NET11_0_OR_GREATER
            PerspectiveDistance = null,
            FovMode = CameraFovMode.Perspective,
            Billboard = BillboardMode.None,
#endif
        };
    }

    private void UpdateElementTransform(ID2D1DeviceContext6 dc, DrawDescription desc)
    {
        Vector3 draw = desc.Draw;
        Vector2 zoom = desc.Zoom;
        Vector3 rotation = desc.Rotation;
        Matrix4x4 camera = desc.Camera;
        Vector2 centerPoint = desc.CenterPoint;
        double opacity = desc.Opacity;
        bool invert = desc.Invert;
        AffineTransform2DInterpolationMode interp2D = desc.ZoomInterpolationMode.ToTransform2D();
        Transform3DInterpolationMode interp3D = desc.ZoomInterpolationMode.ToTransform3D();

        bool empty = input == null
            || zoom.X == 0f
            || zoom.Y == 0f
            || opacity <= 0.0
            || !float.IsFinite(zoom.X)
            || !float.IsFinite(zoom.Y)
            || !float.IsFinite(draw.X)
            || !float.IsFinite(draw.Y)
            || !float.IsFinite(draw.Z);

        if (empty)
        {
            isEmpty = true;
            return;
        }

        if (isFirstUpdate || zoom != lastZoom || interp2D != lastInterp2D || invert != lastInvert || centerPoint != lastCenterPoint)
        {
            zoomEffect.TransformMatrix =
                (invert ? Matrix3x2.CreateScale(-1f, 1f, centerPoint) : Matrix3x2.Identity)
                * Matrix3x2.CreateScale(zoom);
            zoomEffect.InterPolationMode = interp2D;
        }

        // 無限境界入力に対する安全クロップ
        EnsureSafeCropForTransform3D(dc);

        if (isFirstUpdate || interp3D != lastInterp3D)
        {
            renderEffect.InterPolationMode = interp3D;
        }

        if (isFirstUpdate || rotation != lastRotation || draw != lastDraw || camera != lastCamera)
        {
            Matrix4x4 world =
                Matrix4x4.CreateRotationZ((float)Math.PI * rotation.Z / 180f)
                * Matrix4x4.CreateRotationY((float)Math.PI * -rotation.Y / 180f)
                * Matrix4x4.CreateRotationX((float)Math.PI * -rotation.X / 180f)
                * Matrix4x4.CreateTranslation(draw)
                * camera;

#if NET11_0_OR_GREATER
            renderEffect.TransformMatrix = world * CameraFinalizer.BasePerspectiveMatrix;
#else
            renderEffect.TransformMatrix = world;
#endif
        }

        if (isFirstUpdate || opacity != lastOpacity)
        {
            opacityEffect.Matrix = new Matrix5x4
            {
                M11 = 1f,
                M22 = 1f,
                M33 = 1f,
                M44 = (float)opacity,
            };
        }

        // Transform3D の結果が描画可能か検証（カメラ背面などでの例外防止）
        bool validBounds = true;
        try
        {
            RawRectF outBounds = dc.GetImageLocalBounds(renderOutput);
            if (!IsFiniteBounds(outBounds) || outBounds.Right <= outBounds.Left || outBounds.Bottom <= outBounds.Top)
            {
                validBounds = false;
            }
        }
        catch (SharpGenException)
        {
            validBounds = false;
        }

        isEmpty = !validBounds;
        isFirstUpdate = false;
        lastDraw = draw;
        lastZoom = zoom;
        lastRotation = rotation;
        lastCamera = camera;
        lastCenterPoint = centerPoint;
        lastInterp2D = interp2D;
        lastInterp3D = interp3D;
        lastOpacity = opacity;
        lastInvert = invert;
    }

    private void EnsureSafeCropForTransform3D(ID2D1DeviceContext6 dc)
    {
        try
        {
            RawRectF bounds = dc.GetImageLocalBounds(zoomOutput);
            if (IsFiniteBounds(bounds)
                && MathF.Abs(bounds.Left) <= MaxSafeCropExtent
                && MathF.Abs(bounds.Top) <= MaxSafeCropExtent
                && MathF.Abs(bounds.Right) <= MaxSafeCropExtent
                && MathF.Abs(bounds.Bottom) <= MaxSafeCropExtent)
            {
                cropEffect.Rectangle = UnboundedCropRect;
            }
            else
            {
                float left = float.IsFinite(bounds.Left) ? Math.Clamp(bounds.Left, -MaxSafeCropExtent, MaxSafeCropExtent) : -MaxSafeCropExtent;
                float top = float.IsFinite(bounds.Top) ? Math.Clamp(bounds.Top, -MaxSafeCropExtent, MaxSafeCropExtent) : -MaxSafeCropExtent;
                float right = float.IsFinite(bounds.Right) ? Math.Clamp(bounds.Right, -MaxSafeCropExtent, MaxSafeCropExtent) : MaxSafeCropExtent;
                float bottom = float.IsFinite(bounds.Bottom) ? Math.Clamp(bounds.Bottom, -MaxSafeCropExtent, MaxSafeCropExtent) : MaxSafeCropExtent;
                cropEffect.Rectangle = new Vector4(left, top, right, bottom);
            }
        }
        catch (SharpGenException)
        {
            cropEffect.Rectangle = new Vector4(-MaxSafeCropExtent, -MaxSafeCropExtent, MaxSafeCropExtent, MaxSafeCropExtent);
        }
    }

    private static Vector2 ComputeSafeImageCenter(ID2D1DeviceContext6 dc, ID2D1Image image)
    {
        try
        {
            RawRectF bounds = dc.GetImageLocalBounds(image);
            if (IsFiniteBounds(bounds) && bounds.Right > bounds.Left && bounds.Bottom > bounds.Top)
            {
                return new Vector2((bounds.Left + bounds.Right) * 0.5f, (bounds.Top + bounds.Bottom) * 0.5f);
            }
        }
        catch (SharpGenException)
        {
        }
        return Vector2.Zero;
    }

    private static bool IsFiniteBounds(RawRectF bounds)
    {
        return float.IsFinite(bounds.Left)
            && float.IsFinite(bounds.Top)
            && float.IsFinite(bounds.Right)
            && float.IsFinite(bounds.Bottom);
    }
}

