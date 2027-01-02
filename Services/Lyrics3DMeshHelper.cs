using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace WatchiM.Services;

/// <summary>
/// Generates perspective-correct 3D ribbon/planar meshes and matching camera geometry for Viewport2DVisual3D elements.
/// </summary>
public static class Lyrics3DMeshHelper
{
    private const double UnitsPerHundredDip = 100.0;
    private const double LyricsFieldOfViewDegrees = 45.0;
    private const double VinylFieldOfViewDegrees = 45.0;

    public static (MeshGeometry3D Mesh, Point3D CameraPosition, Point3D PivotCenter) BuildGeometry(
        double viewportWidth,
        double viewportHeight)
    {
        double wDip = Math.Max(200.0, viewportWidth);
        double hDip = Math.Max(120.0, viewportHeight);

        double halfW = wDip / (2.0 * UnitsPerHundredDip);
        double halfH = hDip / (2.0 * UnitsPerHundredDip);

        const double insetX = 0.08;
        const double insetY = 0.06;
        double planeW = Math.Max(1.0, 2.0 * halfW - insetX * 2.0);
        double planeH = Math.Max(0.6, 2.0 * halfH - insetY * 2.0);
        double leftX = -halfW + insetX;

        MeshGeometry3D mesh = BuildSubdividedMesh(
            cols: 20,
            rows: 8,
            leftX: leftX,
            planeW: planeW,
            planeH: planeH,
            applyRibbonCurve: true);

        double halfFovRad = (LyricsFieldOfViewDegrees * 0.5) * Math.PI / 180.0;
        double cameraZ = halfW / Math.Tan(halfFovRad);
        var cameraPos = new Point3D(0.0, 0.04, cameraZ);
        var pivotCenter = new Point3D(leftX, 0.0, 0.0);

        return (mesh, cameraPos, pivotCenter);
    }

    /// <summary>
    /// Builds a flat 1:1 perspective-matched quad for 2x supersampled lyric rendering (zero distortion, HighQuality downsampling).
    /// </summary>
    public static (MeshGeometry3D Mesh, Point3D CameraPosition) BuildFlatGeometry(
        double viewportWidth,
        double viewportHeight)
    {
        double wDip = Math.Max(200.0, viewportWidth);
        double hDip = Math.Max(120.0, viewportHeight);

        double halfW = wDip / (2.0 * UnitsPerHundredDip);
        double halfH = hDip / (2.0 * UnitsPerHundredDip);

        MeshGeometry3D mesh = BuildSubdividedMesh(
            cols: 2,
            rows: 2,
            leftX: -halfW,
            planeW: 2.0 * halfW,
            planeH: 2.0 * halfH,
            applyRibbonCurve: false);

        double halfFovRad = (LyricsFieldOfViewDegrees * 0.5) * Math.PI / 180.0;
        double cameraZ = halfW / Math.Tan(halfFovRad);
        return (mesh, new Point3D(0.0, 0.0, cameraZ));
    }

    public static (MeshGeometry3D Mesh, Point3D CameraPosition) BuildVinylGeometry(double sizeDip)
    {
        double s = Math.Max(160.0, sizeDip);
        double half = s / (2.0 * UnitsPerHundredDip);
        double span = 2.0 * half;

        MeshGeometry3D mesh = BuildSubdividedMesh(
            cols: 8,
            rows: 8,
            leftX: -half,
            planeW: span,
            planeH: span,
            applyRibbonCurve: false);

        double halfFovRad = (VinylFieldOfViewDegrees * 0.5) * Math.PI / 180.0;
        double cameraZ = half / Math.Tan(halfFovRad);
        return (mesh, new Point3D(0.0, 0.0, cameraZ));
    }

    private static MeshGeometry3D BuildSubdividedMesh(
        int cols,
        int rows,
        double leftX,
        double planeW,
        double planeH,
        bool applyRibbonCurve)
    {
        var positions = new Point3DCollection((rows + 1) * (cols + 1));
        var normals = new Vector3DCollection((rows + 1) * (cols + 1));
        var texCoords = new PointCollection((rows + 1) * (cols + 1));
        var indices = new Int32Collection(rows * cols * 6);

        for (int r = 0; r <= rows; r++)
        {
            double v = r / (double)rows;
            double yBase = (0.5 - v) * planeH;

            for (int c = 0; c <= cols; c++)
            {
                double u = c / (double)cols;
                double xBase = leftX + u * planeW;

                double y = yBase;
                double z = 0.0;
                var normal = new Vector3D(0.0, 0.0, 1.0);

                if (applyRibbonCurve)
                {
                    // Left edge stays anchored forward (u=0); right edge curves gracefully into -Z depth (u=1).
                    double twistRad = (16.0 * Math.PI / 180.0) * Math.Pow(u, 1.35);
                    double zCurve = -0.34 * u * u;
                    double yLift = 0.10 * u * u;

                    y = yBase * Math.Cos(twistRad) + yLift;
                    z = zCurve + yBase * Math.Sin(twistRad);
                    normal = new Vector3D(0.0, -Math.Sin(twistRad), Math.Cos(twistRad));
                    normal.Normalize();
                }

                positions.Add(new Point3D(xBase, y, z));
                normals.Add(normal);
                texCoords.Add(new System.Windows.Point(u, v));
            }
        }

        int stride = cols + 1;
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int i00 = r * stride + c;
                int i10 = (r + 1) * stride + c;
                int i11 = (r + 1) * stride + (c + 1);
                int i01 = r * stride + (c + 1);

                indices.Add(i00);
                indices.Add(i10);
                indices.Add(i11);

                indices.Add(i00);
                indices.Add(i11);
                indices.Add(i01);
            }
        }

        var mesh = new MeshGeometry3D
        {
            Positions = positions,
            Normals = normals,
            TextureCoordinates = texCoords,
            TriangleIndices = indices
        };
        mesh.Freeze();
        return mesh;
    }
}
