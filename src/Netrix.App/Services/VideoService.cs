using LibVLCSharp.Shared;

namespace Netrix.App.Services;

/// <summary>
/// One LibVLC instance for the app (it's heavy to create). LibVLC is LGPL-2.1 and loaded as separate DLLs.
/// </summary>
public sealed class VideoService : IDisposable
{
    private readonly Lazy<LibVLC> _libVlc = new(() =>
    {
        LibVLCSharp.Shared.Core.Initialize();
        // Quiet logging; no video title overlay; hardware decoding where available.
        return new LibVLC("--quiet", "--no-video-title-show", "--avcodec-hw=any");
    });

    public LibVLC LibVlc => _libVlc.Value;

    public MediaPlayer CreatePlayer() => new(LibVlc) { EnableHardwareDecoding = true, Mute = true };

    /// <summary>RTSP media with the login in the URL (live555 handles Digest) and TCP transport, which survives site Wi-Fi better.</summary>
    public Media CreateRtspMedia(Uri stream, string username, string password)
    {
        var withLogin = new UriBuilder(stream)
        {
            UserName = Uri.EscapeDataString(username),
            Password = Uri.EscapeDataString(password),
        }.Uri;
        return new Media(LibVlc, withLogin, ":rtsp-tcp", ":network-caching=400", ":rtsp-frame-buffer-size=500000");
    }

    public void Dispose()
    {
        if (_libVlc.IsValueCreated) _libVlc.Value.Dispose();
    }
}
