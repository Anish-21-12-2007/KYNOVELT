namespace KYNOVELT.Core;

// Reserved for the voice milestone. The text prototype registers no audio services.
public sealed record EncodedAudio(string MediaType, ReadOnlyMemory<byte> Data);

public interface ISpeechRecognitionProvider
{
    Task<string> TranscribeAsync(EncodedAudio speech, CancellationToken cancellation);
}

public interface ISpeechSynthesisProvider
{
    Task<EncodedAudio> SynthesizeAsync(string text, CancellationToken cancellation);
}

// A native audio model can propose the same untrusted request as a text model.
public interface IAudioToolProvider
{
    Task<ToolRequest> RequestAsync(EncodedAudio instruction, CancellationToken cancellation);
}
