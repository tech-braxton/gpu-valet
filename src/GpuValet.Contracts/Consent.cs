using System.Collections.Generic;

namespace GpuValet.Contracts;

/// <summary>
/// What a user has to agree to before the trial. The app and valetctl show every point, word for word. Raise the version
/// with every change in meaning: the service refuses an older one.
/// </summary>
public static class Consent
{
    public const int Version = 3;

    public static IReadOnlyList<string> Points(SigningRoute route) => new[]
    {
        "The trial takes about 3 minutes. It parks the NVIDIA GPU, checks that it turns off and stays off when a program calls it, and then brings the GPU back.",
        "To park the GPU, GPU Valet replaces the driver of the NVIDIA GPU and of everything else on its card, such as its audio. NVIDIA's files stay on your PC.",
        "If the NVIDIA GPU also runs a USB-C port, whatever is plugged in there disconnects while the GPU is parked.",
        "Your laptop could freeze, and you would lose unsaved work. Save your work and close other programs first.",
        "If it freezes, hold the power button for 10 seconds, then start the laptop again. GPU Valet brings the GPU back by itself. Give it 2 minutes.",
        route == SigningRoute.PublicCertificate
            ? "Windows only installs drivers it trusts. For a few seconds during each switch, your PC trusts the publisher of GPU Valet's driver."
            : "Windows only installs drivers it trusts. Your PC makes its own certificate, signs this one driver with it, and deletes the signing key at once. The certificate is trusted only for a few seconds during each switch.",
    };
}
