namespace Agnia.Core;

internal sealed partial class SimilarityFeedback
{
    private sealed record TempoTrainingState(string Signature, float[] Weights);

    private sealed class TempoPredictor(Dictionary<string, TrackProfile> profiles, Dictionary<string, float[]> vectors)
    {
        private readonly (string Path, int Rating, float[] Input)[] _examples = profiles
            .Where(item => item.Value.Tempo > 0 && vectors.ContainsKey(item.Key)).OrderBy(item => item.Key, Paths)
            .Select(item => (item.Key, item.Value.Tempo, NormalizeAudioVector(vectors[item.Key]))).ToArray();
        private readonly float[] _weights = new float[Dimensions + 1];
        private string? _signature;

        internal bool HasExamples => _examples.Length > 0;
        private string Signature => _signature ??= TrainingSignature(
            _examples.Select(example => (example.Path, example.Rating)).ToDictionary(example => example.Path, example => example.Rating, Paths),
            _examples.Select(example => KeyValuePair.Create(example.Path, vectors[example.Path])));

        internal TempoTrainingState? Save() => HasExamples ? new(Signature, (float[])_weights.Clone()) : null;

        internal bool Restore(TempoTrainingState? saved)
        {
            if (saved is not { Weights.Length: Dimensions + 1 } || saved.Signature != Signature ||
                saved.Weights.Any(weight => !float.IsFinite(weight) || Math.Abs(weight) > 4f))
                return false;
            saved.Weights.CopyTo(_weights, 0);
            return true;
        }

        internal void Train(int epochs, CancellationToken token = default)
        {
            if (!HasExamples)
                return;
            var gradient = new float[_weights.Length];
            var rate = 0.6f / _examples.Length;
            for (int epoch = 0; epoch < epochs; epoch++)
            {
                token.ThrowIfCancellationRequested();
                Array.Clear(gradient);
                foreach (var (_, rating, input) in _examples)
                {
                    float output = Evaluate(input);
                    float target = 2f * (rating - 1) / (TrackProfile.MaxTempo - 1) - 1f;
                    float error = (output - target) * (1f - output * output);
                    for (int i = 0; i < Dimensions; i++)
                        gradient[i] += error * input[i];
                    gradient[Dimensions] += error;
                }
                for (int i = 0; i < _weights.Length; i++)
                    _weights[i] = Math.Clamp(_weights[i] - rate * gradient[i], -4f, 4f);
            }
        }

        internal int? Predict(float[]? vector)
        {
            if (!ValidVector(vector) || _examples.Select(example => example.Rating).Distinct().Take(2).Count() < 2)
                return null;
            float value = 1f + (Evaluate(NormalizeAudioVector(vector!)) + 1f) * (TrackProfile.MaxTempo - 1) / 2f;
            return Math.Clamp((int)MathF.Round(value), 1, TrackProfile.MaxTempo);
        }

        private float Evaluate(float[] input)
        {
            float logit = _weights[Dimensions];
            for (int i = 0; i < Dimensions; i++)
                logit += _weights[i] * input[i];
            return MathF.Tanh(logit);
        }
    }

    private static float[] NormalizeAudioVector(float[] input)
    {
        double length = Math.Sqrt(input.Sum(value => (double)value * value));
        return length > 0 ? input.Select(value => (float)(value / length)).ToArray() : input;
    }

    internal int? PredictTempo(float[]? vector) => _model.Tempo.Predict(vector);

    internal bool SaveTempo(string path, int tempo)
    {
        if (AssignmentFor(path) is { } assignment && FindPreset(assignment.Key) is not null)
            return SaveAssignment(path, assignment with { TempoOverride = tempo });
        return SaveProfile(path, ProfileFor(path) with { Tempo = tempo });
    }
}
