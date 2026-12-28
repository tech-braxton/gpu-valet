param(
    [Parameter(Mandatory)][string]$Driver,
    [Parameter(Mandatory)][ValidateSet('LocalCertificate','PublicCertificate')][string]$Route,
    [Parameter(Mandatory)][string]$OutputFile
)
$ErrorActionPreference = 'Stop'
function Get-Pin($Extension) {
    (Get-FileHash -Algorithm SHA256 -LiteralPath "$Driver\GpuValetPark.$Extension").Hash.ToUpperInvariant()
}
@"
namespace GpuValet.Core;
internal static class DriverPins
{
    public const GpuValet.Contracts.SigningRoute Route = GpuValet.Contracts.SigningRoute.$Route;
    public const string Inf = "$(Get-Pin inf)";
    public const string Dll = "$(Get-Pin dll)";
    public const string Catalog = "$(Get-Pin cat)";
}
"@ | Set-Content -LiteralPath $OutputFile -Encoding ascii
