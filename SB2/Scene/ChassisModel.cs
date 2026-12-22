using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace SB2;

// 与固件相同的坐标系和单位。X 向前，Y 向左，Z 向上，长度用 m。
internal sealed class ChassisModel
{
    private static readonly MeshGeometry3D Cube = Prism(4, square: true);
    private static readonly MeshGeometry3D Octagon = Prism(8);
    private static readonly MeshGeometry3D Cylinder = Prism(32);
    private static readonly Material Shell = Paint(0x233b58);
    private static readonly Material Edge = Paint(0xb3c7d8);
    private static readonly Material Blue = Paint(0x2765ac);
    private static readonly Material Rubber = Paint(0x142335);
    private static readonly Material Tread = Paint(0x425467);
    private static readonly Material Red = Paint(0xff334c, true);
    private static readonly Material Teal = Paint(0x57f7d2, true);
    private static readonly Material White = Paint(0xffffff, true);
    private static readonly Material Online = Paint(0x0bcfa1, true);
    private static readonly Material Unknown = Paint(0x98aebf, true);
    private static readonly Material Selected = Paint(0xffce43, true);
    private static readonly Material Plate = NumberPlate(0x102034);
    private static readonly Material Hit = NumberPlate(0xdc5b0c);
    private static readonly Material Impact = NumberPlate(0x863ac7);

    public Model3DGroup Root { get; } = new();
    public Wheel[] Wheels { get; }
    private readonly GeometryModel3D[] _plates = new GeometryModel3D[4];

    public ChassisModel()
    {
        Root.Children.Add(new AmbientLight(Color.FromRgb(128, 145, 164)));
        Root.Children.Add(new DirectionalLight(Colors.White, new Vector3D(2, -3, -5)));
        Root.Children.Add(new DirectionalLight(Color.FromRgb(175, 196, 226), new Vector3D(-4, 2, -1)));

        Part(Root, Octagon, Shell, 0, 0, .105, .166, .166, .058);
        Part(Root, Octagon, Edge, 0, 0, .137, .158, .158, .008);
        Part(Root, Octagon, Shell, 0, 0, .145, .142, .142, .012);
        Arrow(Root, Teal, .152, .084);
        for (int i = -3; i <= 3; i++)
            foreach (int sign in new[] { -1, 1 })
                Box(Root, Rubber, i * .014, sign * .087, .152, .007, .025, .002);

        for (int side = 0; side < 4; side++)
        {
            var plate = Group(Root, new RotateTransform3D(new AxisAngleRotation3D(new(0, 0, 1), side * 90)));
            Box(plate, Edge, .185, 0, .11, .10, .044, .026);
            Box(plate, Shell, .231, 0, .115, .024, .23, .137);
            var face = new MeshGeometry3D
            {
                Positions = [new(.244, -.109, .052), new(.244, .109, .052), new(.244, .109, .178), new(.244, -.109, .178)],
                TextureCoordinates = [new(0, 1), new(1, 1), new(1, 0), new(0, 0)],
                TriangleIndices = [0, 1, 2, 0, 2, 3]
            };
            face.Freeze();
            _plates[side] = new GeometryModel3D(face, Plate);
            plate.Children.Add(_plates[side]);
            foreach (int sign in new[] { -1, 1 })
                Box(plate, Red, .246, sign * .098, .115, .006, .011, .106);
            if (side == 2)
            {
                Box(plate, Shell, .231, 0, .194, .028, .209, .023);
                Box(plate, Red, .235, 0, .202, .029, .196, .014);
            }
        }
        Wheels = [new(Root, .187, .187), new(Root, .187, -.187),
                  new(Root, -.187, .187), new(Root, -.187, -.187)];
    }

    public void Flash(int side, bool? impact) =>
        _plates[side].Material = impact switch { true => Impact, false => Hit, null => Plate };

    internal sealed class Wheel
    {
        public double X { get; }
        public double Y { get; }
        public double Yaw { get; private set; }
        public bool HasAngle { get; private set; }
        public bool? Steer { get; private set; }
        public bool? Drive { get; private set; }

        private readonly AxisAngleRotation3D _yaw = new(new(0, 0, 1), 0);
        private readonly AxisAngleRotation3D _roll = new(new(0, 1, 0), 0);
        private readonly GeometryModel3D _housing, _steerLamp, _arrow;
        private readonly List<GeometryModel3D> _driveLamps = [];

        public Wheel(Model3DGroup root, double x, double y)
        {
            X = x;
            Y = y;
            Box(root, Edge, x / 2, y / 2, .13, Math.Sqrt(x * x + y * y), .062, .022, Math.Atan2(y, x));
            var mount = Group(root, new TranslateTransform3D(x, y, 0));
            Drum(mount, Edge, .146, .056, .021);
            _housing = Drum(mount, Blue, .184, .055, .059);
            _steerLamp = Drum(mount, Unknown, .215, .056, .009);
            Drum(mount, Shell, .222, .046, .007);
            for (int i = 0; i < 6; i++)
            {
                double a = i * Math.Tau / 6;
                Part(mount, Cylinder, Edge, .041 * Math.Cos(a), .041 * Math.Sin(a), .226, .0025, .0025, .001);
            }

            // 转向绕 Z 轴，轮胎再绕局部 Y 轴滚动。
            var swivel = Group(mount, new RotateTransform3D(_yaw));
            _arrow = Arrow(swivel, null, .227, .037);
            var hub = Group(swivel, new TranslateTransform3D(0, 0, .058));
            var tire = Group(hub, new RotateTransform3D(_roll));
            Part(tire, Cylinder, Rubber, 0, 0, 0, .058, .058, .057, rx: 90);
            for (int i = 0; i < 12; i++)
            {
                double a = i * Math.Tau / 12;
                var strip = Part(tire, Cube, Tread, .058 * Math.Sin(a), 0, .058 * Math.Cos(a),
                    .009, .055, .002, ry: i * 30);
                if (i == 0) _driveLamps.Add(strip);
            }
            foreach (int sign in new[] { -1, 1 })
            {
                var rim = Group(tire, new RotateTransform3D(new AxisAngleRotation3D(new(1, 0, 0), -90 * sign)));
                Drum(rim, Edge, .030, .042, .005);
                _driveLamps.Add(Drum(rim, Unknown, .034, .032, .004));
                Drum(rim, Shell, .038, .014, .005);
                Box(rim, Edge, .021, 0, .037, .013, .005, .002);
            }
        }

        public bool Update(bool? steer, bool? drive, float[]? values, double dt)
        {
            bool hasAngle = steer == true && values is { Length: >= 4 } && float.IsFinite(values[3]);
            double yaw = hasAngle ? Math.IEEERemainder(values![3], Math.Tau) : 0;
            bool changed = Steer != steer || Drive != drive || HasAngle != hasAngle || Yaw != yaw;
            (Steer, Drive, HasAngle, Yaw) = (steer, drive, hasAngle, yaw);
            if (changed)
            {
                _yaw.Angle = yaw * 180 / Math.PI;
                _arrow.Material = hasAngle ? White : null;
                _housing.Material = steer == false ? Red : Blue;
            }
            if (drive == true && dt > 0 && values is { Length: >= 2 } && float.IsFinite(values[1]) && values[1] != 0)
                _roll.Angle = (_roll.Angle + values[1] * dt * 180 / Math.PI) % 360;
            return changed;
        }

        public void Highlight(bool steer, bool drive)
        {
            static Material Lamp(bool? state, bool selected) =>
                state == false ? Red : selected ? Selected : state == true ? Online : Unknown;

            _steerLamp.Material = Lamp(Steer, steer);
            foreach (var lamp in _driveLamps) lamp.Material = Lamp(Drive, drive);
        }
    }

    private static Material Paint(int rgb, bool luminous = false)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        Material material = luminous ? Glow(brush) : new DiffuseMaterial(brush);
        material.Freeze();
        return material;
    }

    // WPF 在没有漫反射材质时会把环境光叠加到自发光颜色上。
    private static Material Glow(Brush brush) => new MaterialGroup
    {
        Children = [new DiffuseMaterial(Brushes.Black), new EmissiveMaterial(brush)]
    };

    private static Material NumberPlate(int rgb)
    {
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)),
                null, new Rect(0, 0, 218, 126));
            var number = new FormattedText("3", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Arial"), FontStyles.Normal, FontWeights.Black, FontStretches.Normal),
                118, Brushes.White, 1);
            dc.DrawText(number, new Point(109 - number.Width / 2, 63 - number.Height / 2));
        }
        var material = Glow(new DrawingBrush(drawing));
        material.Freeze();
        return material;
    }

    private static Model3DGroup Group(Model3DGroup parent, Transform3D transform)
    {
        var group = new Model3DGroup { Transform = transform };
        parent.Children.Add(group);
        return group;
    }

    private static GeometryModel3D Part(Model3DGroup parent, MeshGeometry3D mesh, Material material,
        double x, double y, double z, double sx, double sy, double sz, double rx = 0, double ry = 0, double rz = 0)
    {
        var matrix = Matrix3D.Identity;
        matrix.Scale(new(sx, sy, sz));
        if (rx != 0) matrix.Rotate(new Quaternion(new(1, 0, 0), rx));
        if (ry != 0) matrix.Rotate(new Quaternion(new(0, 1, 0), ry));
        if (rz != 0) matrix.Rotate(new Quaternion(new(0, 0, 1), rz));
        matrix.Translate(new(x, y, z));
        var transform = new MatrixTransform3D(matrix);
        transform.Freeze();
        var part = new GeometryModel3D(mesh, material) { Transform = transform };
        parent.Children.Add(part);
        return part;
    }

    private static void Box(Model3DGroup parent, Material material, double x, double y, double z,
        double w, double d, double h, double angle = 0) =>
        Part(parent, Cube, material, x, y, z, w, d, h, rz: angle * 180 / Math.PI);

    private static GeometryModel3D Drum(Model3DGroup parent, Material material, double z, double r, double h) =>
        Part(parent, Cylinder, material, 0, 0, z, r, r, h);

    private static GeometryModel3D Arrow(Model3DGroup parent, Material? material, double z, double size)
    {
        var mesh = new MeshGeometry3D
        {
            Positions = [new(size, 0, z), new(-.68 * size, .64 * size, z),
                         new(-.34 * size, 0, z), new(-.68 * size, -.64 * size, z)],
            TriangleIndices = [0, 1, 2, 0, 2, 3]
        };
        mesh.Freeze();
        var arrow = new GeometryModel3D { Geometry = mesh, Material = material };
        parent.Children.Add(arrow);
        return arrow;
    }

    // 共用三个冻结网格，顶面、底面和侧壁分开索引，保持端面边缘清晰。
    private static MeshGeometry3D Prism(int sides, bool square = false)
    {
        var mesh = new MeshGeometry3D();
        void Triangle(int a, int b, int c)
        {
            mesh.TriangleIndices.Add(a);
            mesh.TriangleIndices.Add(b);
            mesh.TriangleIndices.Add(c);
        }

        Point3D Bottom(int i)
        {
            double angle = (i + .5) * Math.Tau / sides;
            double r = square ? Math.Sqrt(.5) : 1;
            return new Point3D(r * Math.Cos(angle), r * Math.Sin(angle), -.5);
        }
        for (int i = 0; i < sides; i++)
        {
            var p = Bottom(i);
            mesh.Positions.Add(p);
            mesh.Positions.Add(p + new Vector3D(0, 0, 1));
            if (i > 1)
            {
                Triangle(0, i * 2, i * 2 - 2);
                Triangle(1, i * 2 - 1, i * 2 + 1);
            }
        }
        for (int i = 0; i < sides; i++)
        {
            int start = mesh.Positions.Count;
            int a = i * 2, b = (i + 1) % sides * 2;
            mesh.Positions.Add(mesh.Positions[a]);
            mesh.Positions.Add(mesh.Positions[b]);
            mesh.Positions.Add(mesh.Positions[b + 1]);
            mesh.Positions.Add(mesh.Positions[a + 1]);
            Triangle(start, start + 1, start + 2);
            Triangle(start, start + 2, start + 3);
        }
        mesh.Freeze();
        return mesh;
    }
}
