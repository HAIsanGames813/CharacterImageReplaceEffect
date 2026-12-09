using System.Runtime.CompilerServices;
using YukkuriMovieMaker.Commons;

namespace CharacterImageReplaceEffect.Composition;

internal sealed class CharacterReplaceComposer
{
    readonly ConditionalWeakTable<IGraphicsDevicesAndContext, CompositeSession> sessions = new();
    internal CompositeSession GetOrCreateSession(IGraphicsDevicesAndContext devices) => sessions.GetOrCreateValue(devices);
}
