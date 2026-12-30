using HSAssist.Core.Audio;
using HSAssist.Core.Models;
using HSAssist.Core.Separation;

namespace HSAssist.Core.Drums;

/// <summary>What a transcriber gets: the drum stem, and the kit split of it when one was made.</summary>
public sealed record DrumTranscriptionInput(AudioBuffer DrumStem, StemSet? Kit);

/// <summary>Drum audio in, drum hits out. Implemented by onset rules and by neural transcribers alike.</summary>
public interface IDrumTranscriber : IModel
{
    IReadOnlyList<DrumHit> Transcribe(DrumTranscriptionInput input, CancellationToken cancellationToken = default);
}
