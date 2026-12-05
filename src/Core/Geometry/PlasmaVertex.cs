using System.Numerics;
using System.Runtime.InteropServices;

namespace SkyFawkes.Geometry;

/// <summary>
/// GPU vertex for the plasma shells, exactly 32 bytes:
/// position (R32G32B32_SFLOAT, offset 0), normal (R32G32B32_SFLOAT, offset 12),
/// expPos = open +X/+Y/+Z and sharpness (R8G8B8A8_UNORM, offset 24),
/// expNeg = open -X/-Y/-Z and the shells' shape (<see cref="Geometry.ShellShape"/>: their sharpness in the high four
/// bits, the outline spread in the low four; R8G8B8A8_UNORM, offset 28).
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct PlasmaVertex
{
    public const int SizeInBytes = 32;
    public const int PositionOffset = 0;
    public const int NormalOffset = 12;
    public const int ExposurePositiveOffset = 24;
    public const int ExposureNegativeOffset = 28;

    public Vector3 Position;
    public Vector3 Normal;
    public byte OpenPosX, OpenPosY, OpenPosZ, Sharpness;
    public byte OpenNegX, OpenNegY, OpenNegZ, ShellShape;
}
