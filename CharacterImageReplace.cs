using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using System.Runtime.CompilerServices;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Settings;
using CharacterImageReplaceEffect.Composition;
using CharacterImageReplaceEffect.Patching;
using YukkuriMovieMaker.ItemEditor.CustomVisibilityAttributes;

namespace CharacterImageReplaceEffect;

[VideoEffect("文字を画像に置換", [VideoEffectCategories.Decoration], ["文字", "画像", "置換"], IsAviUtlSupported = false)]
public sealed class CharacterImageReplace : VideoEffectBase, IFileItem
{
    public override string Label => string.IsNullOrWhiteSpace(TargetCharacter)
        ? "文字を画像に置換"
        : $"文字を画像に置換 [{TargetCharacter}]";

    [Display(Name="対象文字", GroupName="置換")]
    [TextEditor(AcceptsReturn = false)]
    public string TargetCharacter { get => targetCharacter; set => Set(ref targetCharacter, value, nameof(TargetCharacter), nameof(Label)); }
    string targetCharacter = string.Empty;

    [Display(Name="画像を合成", GroupName="置換", Description="個別に処理した文字を1枚に合成します。")]
    [ToggleSlider]
    public bool RecomposeCharacters { get => recomposeCharacters; set => Set(ref recomposeCharacters, value); }
    bool recomposeCharacters = true;

    [Display(Name="置換画像", GroupName="置換")]
    [FileSelector(FileGroupType.None, FileGroup = FileGroupType.ImageItem, ShowThumbnail = true)]
    public string? ImagePath { get => imagePath; set => Set(ref imagePath, value); }
    string? imagePath;

    [Display(Name="拡大率", GroupName="配置", Order=3)]
    [AnimationSlider("F1", "%", 0, 100)]
    public Animation ImageScale { get; } = new(100, 0, 1000);

    [Display(Name="オフセット X", GroupName="配置", Order=0)]
    [AnimationSlider("F1", "px", -500, 500)]
    public Animation OffsetX { get; } = new(0, -10000, 10000);

    [Display(Name="オフセット Y", GroupName="配置", Order=1)]
    [AnimationSlider("F1", "px", -500, 500)]
    public Animation OffsetY { get; } = new(0, -10000, 10000);

    [Display(Name="中心位置 X", GroupName="配置", Description="文字揃え位置を基準に画像の中心位置をX方向へ移動します。回転時は移動後の中心を軸にします。", Order=5)]
    [AnimationSlider("F1", "px", -500, 500)]
    public Animation CenterX { get; } = new(0, -10000, 10000);

    [Display(Name="中心位置 Y", GroupName="配置", Description="文字揃え位置を基準に画像の中心位置をY方向へ移動します。回転時は移動後の中心を軸にします。", Order=6)]
    [AnimationSlider("F1", "px", -500, 500)]
    public Animation CenterY { get; } = new(0, -10000, 10000);

    [Display(Name="回転角", GroupName="配置", Order=4)]
    [AnimationSlider("F1", "°", -360, 360)]
    public Animation Rotation { get; } = new(0, -360, 360);

    [Display(Name="不透明度", GroupName="配置", Order=2)]
    [AnimationSlider("F1", "%", 0, 100)]
    public Animation Opacity { get; } = new(100, 0, 100);

    [Display(Name="自動文字調整", GroupName="配置", Description="自動で文字の位置を画像に重ならないように調整します。", Order=7)]
    [ToggleSlider]
    public bool ShiftFollowingCharacters { get => shiftFollowingCharacters; set => Set(ref shiftFollowingCharacters, value); }
    bool shiftFollowingCharacters = true;

    [Display(Name="拡大率を反映", GroupName="配置", Description="自動文字調整の範囲計算に拡大率を反映します。", Order=8)]
    [ShowPropertyEditorWhen(nameof(ShiftFollowingCharacters), true)]
    [ToggleSlider]
    public bool ReflectScaleInAutoAdjust { get => reflectScaleInAutoAdjust; set => Set(ref reflectScaleInAutoAdjust, value); }
    bool reflectScaleInAutoAdjust = true;

    [Display(Name="回転を反映", GroupName="配置", Description="自動文字調整の範囲計算に回転を反映します。", Order=9)]
    [ShowPropertyEditorWhen(nameof(ShiftFollowingCharacters), true)]
    [ToggleSlider]
    public bool ReflectRotationInAutoAdjust { get => reflectRotationInAutoAdjust; set => Set(ref reflectRotationInAutoAdjust, value); }
    bool reflectRotationInAutoAdjust;

    [Display(Name="画像に適用する映像エフェクト", GroupName="画像エフェクト")]
    [VideoEffectSelector(PropertyEditorSize = PropertyEditorSize.FullWidth)]
    public ImmutableList<IVideoEffect> Effects { get => effects; set => Set(ref effects, value); }
    ImmutableList<IVideoEffect> effects = [];

    readonly ConditionalWeakTable<IGraphicsDevicesAndContext, CharacterLayoutState> layoutStates = new();
    internal CharacterLayoutState GetLayoutState(IGraphicsDevicesAndContext devices) => layoutStates.GetOrCreateValue(devices);
    internal CharacterReplaceComposer Composer { get; } = new();

    public override IVideoEffectProcessor CreateVideoEffect(IGraphicsDevicesAndContext devices) => new CharacterImageReplaceProcessor(devices, this);
    public override IEnumerable<string> CreateExoVideoFilters(int keyFrameIndex, ExoOutputDescription exoOutputDescription) => [];
    protected override IEnumerable<IAnimatable> GetAnimatables() => [ImageScale, OffsetX, OffsetY, CenterX, CenterY, Rotation, Opacity, .. Effects];
    public override IEnumerable<string> GetFiles() => Effects.OfType<IFileItem>().SelectMany(x => x.GetFiles()).Concat(string.IsNullOrWhiteSpace(ImagePath) ? [] : [ImagePath]);
    public override void ReplaceFile(string from, string to) { if (ImagePath == from) ImagePath = to; foreach (var f in Effects.OfType<IFileItem>()) f.ReplaceFile(from,to); }
}



