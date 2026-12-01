using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Agnia.Core;

internal class EncoderInference
{
    private readonly InferenceSession _session;
    private readonly float[] _mean;
    private readonly float[] _std;

    private const int ModelWindowFrames = 2048;
    private const int FeatureBins = 64;

    public EncoderInference(string modelPath, bool useCuda = true)
    {
        using SessionOptions options = new();
#if ANDROID
        options.IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount - 1, 1, 4);
#endif
        try
        {
            if (useCuda)
                options.AppendExecutionProvider_CUDA(0);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"CUDA failed: {ex.Message}.\nFalling back to CPU");
        }

        _session = new(modelPath, options);

        string statsPath = Path.Combine(Path.GetDirectoryName(modelPath) ?? AppDomain.CurrentDomain.BaseDirectory, "stats.json");
        (_mean, _std) = LoadStats(statsPath);
    }

    public float[] GetCoordinates(float[] melData)
    {
        string inputName = _session.InputMetadata.Keys.First();

        float[] preparedData = PrepareInput(melData, ModelWindowFrames, FeatureBins);
        DenseTensor<float> tensor = new(preparedData, [1, ModelWindowFrames, FeatureBins]);
        
        List<NamedOnnxValue> inputs = [ NamedOnnxValue.CreateFromTensor(inputName, tensor) ];

        using var results = _session.Run(inputs);

        float[] output = [.. results[0].AsEnumerable<float>()];
        if (output.Length > 32)
            output = output.Take(32).ToArray();
        else if (output.Length < 32)
            Array.Resize(ref output, 32);

        return output;
    }

    private float[] PrepareInput(float[] rawData, int windowFrames, int bins)
    {
        int targetSize = windowFrames * bins;
        float[] padded = new float[targetSize];

        int sizeToCopy = Math.Min(rawData.Length, targetSize);
        Array.Copy(rawData, padded, sizeToCopy);

        for (int i = 0; i < targetSize; i++)
        {
            float v = (float)Math.Log(1 + padded[i]);
            int b = i % bins;
            if (b < _mean.Length)
                padded[i] = (v - _mean[b]) / (_std[b] > 1e-6f ? _std[b] : 1f);
            else
                padded[i] = v;
        }

        return padded;
    }

    private static (float[] mean, float[] std) LoadStats(string statsPath)
    {
        try
        {
            if (!File.Exists(statsPath))
            {
                Debug.WriteLine($"[Encoder] stats.json not found at '{statsPath}'. Using no-op norm. Run Python nnn.txt training first and copy stats.json + model.onnx!");
                float[] zeros = new float[FeatureBins];
                float[] ones = Enumerable.Repeat(1f, FeatureBins).ToArray();
                return (zeros, ones);
            }

            string json = File.ReadAllText(statsPath);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            float[] mean = root.GetProperty("mean").EnumerateArray().Select(e => e.GetSingle()).ToArray();
            float[] std = root.GetProperty("std").EnumerateArray().Select(e => e.GetSingle()).ToArray();

            if (mean.Length != FeatureBins || std.Length != FeatureBins)
                Debug.WriteLine($"[Encoder] stats dim mismatch: got {mean.Length}, expected {FeatureBins}");

            return (mean, std);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Encoder] Failed to load stats.json: {ex.Message}. Using identity norm.");
            float[] zeros = new float[FeatureBins];
            float[] ones = Enumerable.Repeat(1f, FeatureBins).ToArray();
            return (zeros, ones);
        }
    }
}
