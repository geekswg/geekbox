using Screenbox.Core.Models;

namespace Screenbox.Core.Messages;

/// <summary>
/// Broadcast when the active lyrics document is loaded, replaced or cleared.
/// </summary>
public sealed class LyricsDocumentChangedMessage(LyricsDocument? document)
{
    public LyricsDocument? Document { get; } = document;
}
