using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using System.IO;
using System.Security.Cryptography;

namespace Agnia.Core;

internal static class ContrastiveEncoder
{
    private static readonly string ModelPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "contrastive.onnx");
    private static readonly byte[]? Model = File.Exists(ModelPath) ? File.ReadAllBytes(ModelPath) : null;
    private static readonly Lazy<InferenceSession> Session = new(() => new InferenceSession(Model!));
    private const int EmbeddingSize = 32;
    private const int MaxClips = 5;

    internal static bool Available => Model is not null;
    internal static string CacheFileName { get; } = Model is null
        ? "TracksGlobalCache.json"
        : $"TracksGlobalCache-logmel-v1-embeddings-{Convert.ToHexString(SHA256.HashData(Model))}.json";

    internal static float[] EncodeTrack(string path)
    {
        float[] mel = LogMelSpectrogram.ReadTrack(path);
        const int bins = LogMelSpectrogram.Bins;
        const int frames = LogMelSpectrogram.ClipFrames;
        const int clipValues = frames * bins;
        int lastStart = Math.Max(0, mel.Length / bins - frames);
        int clips = Math.Min(MaxClips, lastStart + 1);
        float[] input = new float[clips * clipValues];
        for (int clip = 0; clip < clips; clip++)
        {
            int start = clips == 1 ? 0 : (int)((long)lastStart * clip / (clips - 1));
            Array.Copy(mel, start * bins, input, clip * clipValues, Math.Min(clipValues, mel.Length));
        }

        var tensor = new DenseTensor<float>(input, [clips, frames, bins]);
        var inputs = new[] { NamedOnnxValue.CreateFromTensor("log_mel", tensor) };
        using var results = Session.Value.Run(inputs);
        var embeddings = results.Single().AsTensor<float>();
        if (embeddings.Rank != 2 || embeddings.Dimensions[0] != clips || embeddings.Dimensions[1] != EmbeddingSize)
            throw new InvalidDataException("The contrastive encoder returned an unexpected embedding shape.");

        float[] vector = new float[EmbeddingSize];
        for (int clip = 0; clip < clips; clip++)
            for (int i = 0; i < vector.Length; i++)
                vector[i] += embeddings[clip, i];

        float norm = MathF.Sqrt(vector.Sum(value => value * value));
        if (!float.IsFinite(norm) || norm <= 1e-12f)
            throw new InvalidDataException("The contrastive encoder returned an invalid track embedding.");
        for (int i = 0; i < vector.Length; i++)
            vector[i] /= norm;
        return vector;
    }
}
