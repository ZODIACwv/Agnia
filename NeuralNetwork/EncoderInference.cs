using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using System.Diagnostics;

namespace Agnia.NeuralNetwork;

internal class EncoderInference
{
    private readonly InferenceSession _session;
    private const int Window = 1536;
    private const int FreqBins = 32;

    public EncoderInference(string modelPath)
    {
        var options = new SessionOptions();
        try
        {
            options.AppendExecutionProvider_CUDA(0);
            Debug.WriteLine("CUDA заведена, летим на видяхе!");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"CUDA сдохла: {ex.Message}.\nПереходим на проц. Будет медленно, но верно.");
        }

        _session = new InferenceSession(modelPath, options);
    }

    public float[] GetCoordinates(float[] melData)
    {
        // melData должен быть размером Window * FreqBins (1536 * 32)
        var inputName = _session.InputMetadata.Keys.First();

        // Форма тензора: [Batch, Window, FreqBins, Channels] -> [1, 1536, 32, 1]
        int[] dimensions = [1, Window, FreqBins, 1];
        var preparedData = PrepareInput(melData, 1536, 32);
        var tensor = new DenseTensor<float>(preparedData, [1, 1536, 32, 1]);

        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor(inputName, tensor)
        };

        using var results = _session.Run(inputs);
        var output = results[0].AsEnumerable<float>().ToArray();

        return output;
    }

    private static float[] PrepareInput(float[] rawData, int window, int freqBins)
    {
        int targetSize = window * freqBins;
        float[] padded = new float[targetSize];

        int sizeToCopy = Math.Min(rawData.Length, targetSize);
        Array.Copy(rawData, padded, sizeToCopy);

        return padded;
    }
}