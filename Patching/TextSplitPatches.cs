using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Plugin.Update;

namespace CharacterImageReplaceEffect.Patching;

public sealed class CharacterImageReplacePatchPlugin : IPlugin
{
    public string Name => "文字を画像に置換";

#pragma warning disable CS0618 // Plugin Portal updater API is currently marked Beta.
    public IPluginUpdater? Updater { get; } = new GitHubReleasesPluginUpdater<CharacterImageReplacePatchPlugin>("HAIsanGames813", "CharacterImageReplaceEffect");
#pragma warning restore CS0618

    public CharacterImageReplacePatchPlugin()
    {
        var harmony = new Harmony("CharacterImageReplaceEffect.TextSplit");
        var update = AccessTools.Method("YukkuriMovieMaker.Player.Video.Items.TextSource:UpdateResource")
            ?? throw new MissingMethodException("TextSource.UpdateResource was not found.");
        harmony.Patch(update, transpiler: new HarmonyMethod(typeof(TextGetterPatch).GetMethod(nameof(TextGetterPatch.Transpiler))));
        harmony.Patch(update, transpiler: new HarmonyMethod(typeof(TextSplitPatch).GetMethod(nameof(TextSplitPatch.Transpiler))));
    }
}

internal static class TextGetterPatch
{
    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var item = AccessTools.Field("YukkuriMovieMaker.Player.Video.Items.TextSource:item")
            ?? throw new MissingFieldException("TextSource.item was not found.");
        var setText = typeof(TextStorage).GetMethod(nameof(TextStorage.SetText), BindingFlags.Public | BindingFlags.Static)!;

        foreach (var code in instructions)
        {
            if (code.opcode == OpCodes.Ret)
            {
                yield return new CodeInstruction(OpCodes.Ldarg_1);
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Ldfld, item);
                yield return new CodeInstruction(OpCodes.Call, setText);
            }
            yield return code;
        }
    }
}

internal static class TextSplitPatch
{
    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var item = AccessTools.Field("YukkuriMovieMaker.Player.Video.Items.TextSource:item")
            ?? throw new MissingFieldException("TextSource.item was not found.");
        var videoEffects = AccessTools.PropertyGetter("YukkuriMovieMaker.Project.Items.TextItem:VideoEffects")
            ?? throw new MissingMethodException("TextItem.VideoEffects was not found.");
        var divided = AccessTools.PropertyGetter("YukkuriMovieMaker.Project.Items.TextItem:IsDevidedPerCharacter")
            ?? AccessTools.PropertyGetter("YukkuriMovieMaker.Project.Items.TextItem:IsDividedPerCharacter")
            ?? throw new MissingMethodException("TextItem per-character split property was not found.");
        var setDivided = typeof(TextSplitPatch).GetMethod(nameof(SetDivided), BindingFlags.Public | BindingFlags.Static)!;

        foreach (var code in instructions)
        {
            yield return code;
            if (code.opcode == OpCodes.Callvirt && code.operand is MethodInfo method && method == divided)
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Ldfld, item);
                yield return new CodeInstruction(OpCodes.Callvirt, videoEffects);
                yield return new CodeInstruction(OpCodes.Call, setDivided);
            }
        }
    }

    public static bool SetDivided(bool original, ImmutableList<IVideoEffect> effects)
        => original || effects.Any(e => e is CharacterImageReplace replace && replace.IsEnabled);
}

