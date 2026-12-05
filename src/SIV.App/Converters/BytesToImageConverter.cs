using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace SIV.App.Converters;

public sealed class BytesToImageConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is not byte[] bytes || bytes.Length == 0)
            return null;

        try
        {
            var bitmap = new BitmapImage();
            using var ras = new InMemoryRandomAccessStream();
            // IMPORTANT: Do NOT wrap AsStreamForWrite() in `using` before SetSource(ras) —
            // disposing the write adapter closes the underlying InMemoryRandomAccessStream and breaks QR rendering.
            var output = ras.AsStreamForWrite();
            output.Write(bytes, 0, bytes.Length);
            output.Flush();
            ras.Seek(0);
            bitmap.SetSource(ras);
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
