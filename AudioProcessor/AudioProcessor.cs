using NAudio.Dsp;
using NAudio.Wave;

public static class AudioProcessor
{
    const int fftSize = 1024;
    const int hopSize = 4096; // Делаем замер РЕЖЕ (примерно 5 раз в секунду)
    const int poolSize = 16;  // Схлопываем 512 частот в 32 полосы

    public static IEnumerable<float> ProcessAudio(string filePath)
    {
        using var reader = new AudioFileReader(filePath);
        var outFormat = new WaveFormat(22050, 1);

        // MediaFoundationResampler иногда капризничает на "ведрах"
        // Если будут ошибки, попробуй WdlResamplingSampleProvider
        using var resampler = new MediaFoundationResampler(reader, outFormat);
        var sampleProvider = resampler.ToSampleProvider();

        float[] readBuffer = new float[hopSize];
        Complex[] complexBuffer = new Complex[fftSize];

        while (true)
        {
            int read = sampleProvider.Read(readBuffer, 0, hopSize);
            // Если прочитали меньше, чем нужно для одного окна FFT - закругляемся
            if (read < fftSize) break;

            // Заполняем комплексный буфер строго из того, что прочитали
            for (int i = 0; i < fftSize; i++)
            {
                complexBuffer[i].X = readBuffer[i];
                complexBuffer[i].Y = 0;
            }

            FastFourierTransform.FFT(true, 10, complexBuffer);

            for (int i = 0; i < fftSize / 2; i += poolSize)
            {
                float avg = 0;
                for (int j = 0; j < poolSize; j++)
                {
                    var c = complexBuffer[i + j];
                    avg += MathF.Sqrt(c.X * c.X + c.Y * c.Y);
                }
                yield return avg / poolSize;
            }
        }
    }
}
