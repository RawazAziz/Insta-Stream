using System;
using System.IO;

namespace InstaStream.Engine.Playback;

public interface IMediaDecoderFactory
{
    IMediaDecoder CreateDecoder(string filePath);
}

public class MediaDecoderFactory : IMediaDecoderFactory
{
    public IMediaDecoder CreateDecoder(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("Media file path cannot be empty.", nameof(filePath));
        }

        if (filePath.StartsWith(TestPatternDecoder.SchemePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return new TestPatternDecoder();
        }

        if (filePath.StartsWith(NdiReceiverDecoder.SchemePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return new NdiReceiverDecoder();
        }

        if (filePath.StartsWith(CameraCaptureDecoder.SchemePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return new CameraCaptureDecoder();
        }

        if (FfmpegStreamDecoder.IsStreamUri(filePath))
        {
            if (FfmpegStreamDecoder.IsAvailable)
            {
                return new FfmpegStreamDecoder();
            }

            if (filePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                filePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                filePath.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase))
            {
                return new MediaFoundationVideoDecoder();
            }

            throw new MediaDecodeException(
                "FFmpeg executable (ffmpeg.exe) was not found for RTMP/SRT/UDP stream input.",
                filePath);
        }

        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        switch (ext)
        {
            case ".png":
            case ".jpg":
            case ".jpeg":
            case ".bmp":
            case ".gif":
            case ".webp":
            case ".tif":
            case ".tiff":
                return new ImageMediaDecoder();

            case ".mp4":
            case ".mov":
            case ".wmv":
            case ".avi":
            case ".mkv":
            case ".m4v":
            case ".mpg":
            case ".mpeg":
            case ".ts":
            case ".vob":
            case ".3gp":
            case ".mp3":
            case ".wav":
            case ".aac":
            case ".m4a":
                return new MediaFoundationVideoDecoder();

            default:
                throw new MediaDecodeException(
                    $"Unsupported media file format '{ext}'. Supported formats: .mp4, .mov, .wmv, .avi, .mkv, .mp3, .wav, .aac, .m4a, .png, .jpg, .bmp, .gif, .webp",
                    filePath);
        }
    }
}
