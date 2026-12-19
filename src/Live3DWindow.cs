using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using Rectangle = System.Drawing.Rectangle;

namespace Assist;

/// How a 3D imagination is seen: turned round its vertical axis (Yaw, degrees), tilted (Pitch, degrees, from above
/// when positive), and zoomed (1: the whole model just fits). Kept with the imagination: its picture is drawn from it,
/// and turning it in live mode changes it.
public sealed record View3D(double Yaw = 45, double Pitch = 33, double Zoom = 1);

/// The 3D stage shared by a 3D imagination's picture and its live view: the same camera and lights, so the picture is
/// exactly what the live view showed when the person left it. Y is up (Sculta's .glb).
sealed class Scene3D
{
    public readonly Viewport3D Port = new() { ClipToBounds = true, IsHitTestVisible = false };
    readonly PerspectiveCamera camera = new() { FieldOfView = 30, NearPlaneDistance = 0.01, FarPlaneDistance = 1000 };
    readonly DirectionalLight key = new(Color.FromRgb(0xF2, 0xF0, 0xEA), new Vector3D(-1, -1, -1));
    ModelVisual3D? shown;
    Point3D centre;
    double radius = 1, width = 1, height = 1;
    public View3D View { get; set; } = new();
    public bool HasModel => shown != null;

    public Scene3D()
    {
        Port.Camera = camera;
        var lights = new Model3DGroup();
        lights.Children.Add(new AmbientLight(Color.FromRgb(0x55, 0x58, 0x60)));
        lights.Children.Add(key);
        lights.Children.Add(new DirectionalLight(Color.FromRgb(0x50, 0x58, 0x68), new Vector3D(1, 0.3, 1)));
        Port.Children.Add(new ModelVisual3D { Content = lights });
    }

    /// The model to show (a new version takes the old one's place; the view stays).
    public bool SetModel(Model3DGroup model)
    {
        var b = model.Bounds;
        if (b.IsEmpty) return false;
        if (shown != null) Port.Children.Remove(shown);
        Port.Children.Add(shown = new ModelVisual3D { Content = model });
        centre = new Point3D(b.X + b.SizeX / 2, b.Y + b.SizeY / 2, b.Z + b.SizeZ / 2);
        radius = Math.Max(1e-3, Math.Sqrt(b.SizeX * b.SizeX + b.SizeY * b.SizeY + b.SizeZ * b.SizeZ) / 2);
        Aim();
        return true;
    }

    public void Size(double w, double h)
    {
        width = Math.Max(1, w); height = Math.Max(1, h);
        Aim();
    }

    /// The camera on its orbit (the view), far enough for the whole model to fit the box at zoom 1; the key light from
    /// over its shoulder.
    public void Aim()
    {
        double hfov = camera.FieldOfView * Math.PI / 180;
        double vfov = 2 * Math.Atan(Math.Tan(hfov / 2) * height / width);
        double fit = radius / Math.Sin(Math.Min(hfov, vfov) / 2) * 1.05;
        double y = View.Yaw * Math.PI / 180, p = View.Pitch * Math.PI / 180;
        var dir = new Vector3D(Math.Cos(p) * Math.Sin(y), Math.Sin(p), Math.Cos(p) * Math.Cos(y));
        camera.Position = centre + dir * (fit / Math.Clamp(View.Zoom, 0.1, 10));
        camera.LookDirection = -dir;
        camera.UpDirection = new Vector3D(0, 1, 0);
        var side = Vector3D.CrossProduct(dir, new Vector3D(0, 1, 0));
        key.Direction = -(dir + side * 0.6 + new Vector3D(0, 0.8, 0));
    }

    /// A still picture of the model from this view, w×h pixels, transparent around it (drawn at twice the size and
    /// shrunk, for smooth edges). UI thread.
    public static BitmapSource Picture(Model3DGroup model, int w, int h, View3D view)
    {
        w = Math.Clamp(w, 16, 2048); h = Math.Clamp(h, 16, 2048);
        const int k = 2;
        var s = new Scene3D { View = view };
        s.SetModel(model);
        s.Size(w, h);
        s.Port.Measure(new Size(w, h));
        s.Port.Arrange(new Rect(0, 0, w, h));
        s.Port.UpdateLayout();
        var big = new RenderTargetBitmap(w * k, h * k, 96 * k, 96 * k, PixelFormats.Pbgra32);
        big.Render(s.Port);
        var small = new WriteableBitmap(new TransformedBitmap(big, new ScaleTransform(1.0 / k, 1.0 / k)));
        small.Freeze();
        return small;
    }
}

/// A 3D imagination in LIVE mode (double-click its picture, or "Make it live"): the model itself, native WPF 3D (no
/// browser), at the picture's place and from the picture's view. Drag turns it, the wheel zooms, the handle at the top
/// left moves it, the corner resizes it; clicking away or Esc hands back to the picture, drawn from where it was left.
/// Turned on by the agent (live="true") it turns slowly by itself and stays on until the person stops it.
public sealed class Live3DWindow : Window
{
    public Rectangle PxRect { get; private set; }
    public string? Label { get; }
    /// Where the person left it (the picture is drawn from here when live mode ends).
    public View3D View => scene.View;

    readonly Scene3D scene = new();
    readonly Border handle, grip;
    readonly TextBlock status = new() { Foreground = Brushes.White, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    bool spinning, turning, closing;
    Point last;
    DateTime lastFrame = DateTime.Now;
    IntPtr hwnd;

    /// Kept on until turned off (the agent asked for it): it turns by itself, clicking elsewhere leaves it on; the ◼
    /// button or a double-click hand back to the picture.
    public bool Stays { get; }

    public Live3DWindow(string? label, Rectangle px, View3D view, bool stays = false)
    {
        Label = label;
        PxRect = px;
        Stays = stays;
        spinning = stays;
        scene.View = view;
        ShowActivated = !stays;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -32000; Top = -32000; Width = 10; Height = 10;
        Title = "Computah 3D imagination (live): " + (label ?? "");

        handle = Corner("✥", "Drag to move it", HorizontalAlignment.Left, VerticalAlignment.Top, Cursors.SizeAll);
        grip = Corner("◢", "Drag to resize it", HorizontalAlignment.Right, VerticalAlignment.Bottom, Cursors.SizeNWSE);
        // 1/255 opaque: clicks on the empty parts reach the window (Windows lets fully transparent pixels fall through)
        var root = new Grid { Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)), Cursor = Cursors.Hand };
        root.Children.Add(scene.Port);
        root.Children.Add(status);
        root.Children.Add(new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xC0, 0x5C, 0xE1, 0xFF)), BorderThickness = new Thickness(1), IsHitTestVisible = false,
        });
        root.Children.Add(handle);
        root.Children.Add(grip);
        var stop = Corner("◼", "Stop: back to the picture", HorizontalAlignment.Right, VerticalAlignment.Top, Cursors.Hand);
        stop.MouseLeftButtonDown += (_, e) => { e.Handled = true; Close(); };
        root.Children.Add(stop);
        Content = root;
        ToolTip = "Drag to turn it, scroll to zoom. Click away or Esc: back to the picture, seen as you left it.";
        root.SizeChanged += (_, _) => scene.Size(root.ActualWidth, root.ActualHeight);

        root.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2) { Close(); return; }
            turning = true; spinning = false;
            last = e.GetPosition(this);
            root.CaptureMouse();
        };
        root.MouseMove += (_, e) =>
        {
            if (!turning) return;
            var p = e.GetPosition(this);
            scene.View = scene.View with { Yaw = scene.View.Yaw - (p.X - last.X) * 0.5, Pitch = Math.Clamp(scene.View.Pitch + (p.Y - last.Y) * 0.4, -85, 85) };
            last = p;
            scene.Aim();
        };
        root.MouseLeftButtonUp += (_, _) => { turning = false; root.ReleaseMouseCapture(); if (Stays) spinning = true; };   // kept on: it goes on turning
        root.MouseWheel += (_, e) =>
        {
            scene.View = scene.View with { Zoom = Math.Clamp(scene.View.Zoom / Math.Pow(0.88, e.Delta / 120.0), 0.3, 6) };
            scene.Aim();
        };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Deactivated += (_, _) => { if (!closing && !Stays) Close(); };
        handle.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            try { DragMove(); } catch { }
            if (Native.GetWindowRect(hwnd, out var r)) PxRect = new Rectangle(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        };
        grip.MouseLeftButtonDown += (_, e) => { e.Handled = true; grip.CaptureMouse(); last = PointToScreen(e.GetPosition(this)); };
        grip.MouseMove += (_, e) =>
        {
            if (!grip.IsMouseCaptured) return;
            var p = PointToScreen(e.GetPosition(this));
            Place(new Rectangle(PxRect.X, PxRect.Y, Math.Max(64, PxRect.Width + (int)(p.X - last.X)), Math.Max(64, PxRect.Height + (int)(p.Y - last.Y))));
            last = p;
        };
        grip.MouseLeftButtonUp += (_, _) => grip.ReleaseMouseCapture();

        SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            if (stays) Native.MakeNoActivate(hwnd);   // the agent turned it on: it never takes the keyboard
            Native.SetCaptureExcluded(hwnd, false);   // it shows in the agent's screenshots, like the picture
            Place(PxRect);
        };
        CompositionTarget.Rendering += Spin;
        Closing += (_, _) => closing = true;
        Closed += (_, _) => CompositionTarget.Rendering -= Spin;
    }

    static Border Corner(string glyph, string tip, HorizontalAlignment h, VerticalAlignment v, Cursor cursor) => new()
    {
        Width = 20, Height = 20, CornerRadius = new CornerRadius(10), Margin = new Thickness(3), HorizontalAlignment = h, VerticalAlignment = v,
        Background = new SolidColorBrush(Color.FromArgb(0xF0, 0x1C, 0x1E, 0x28)), BorderThickness = new Thickness(1),
        BorderBrush = new SolidColorBrush(Color.FromArgb(0xBF, 0x5C, 0xE1, 0xFF)), Cursor = cursor, ToolTip = tip,
        Child = new TextBlock { Text = glyph, Foreground = Brushes.White, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
    };

    void Place(Rectangle r)
    {
        PxRect = r;
        if (hwnd != IntPtr.Zero)
            Native.SetWindowPos(hwnd, IntPtr.Zero, r.X, r.Y, r.Width, r.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    /// While it loads (or when the model couldn't be made): a line in the middle.
    public void ShowStatus(string? text) => status.Text = text ?? "";

    /// The model to show; a new version while it's live takes the old one's place, seen from where the person left it.
    public bool Load(Model3DGroup model)
    {
        if (!scene.SetModel(model)) { ShowStatus("It couldn't be shown live."); return false; }
        ShowStatus(null);
        return true;
    }

    void Spin(object? sender, EventArgs e)
    {
        var now = DateTime.Now;
        double dt = Math.Min(0.1, (now - lastFrame).TotalSeconds);
        lastFrame = now;
        if (!spinning || !scene.HasModel) return;
        scene.View = scene.View with { Yaw = scene.View.Yaw + 12 * dt };   // a slow turn, 30 s around
        scene.Aim();
    }
}

/// Reads the glTF binary (.glb) Sculta writes: meshes (positions, normals, 16/32-bit indices) placed by their nodes'
/// translation/rotation/scale (and children), coloured by their materials (base colour, metallic, roughness, emissive).
static class Glb
{
    public static Model3DGroup Read(byte[] b)
    {
        if (b.Length < 20 || BitConverter.ToUInt32(b, 0) != 0x46546C67) throw new InvalidDataException("not a .glb");
        int jsonLen = BitConverter.ToInt32(b, 12);
        using var doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(b, 20, jsonLen));
        var j = doc.RootElement;
        int binAt = 20 + jsonLen + 8;
        var accessors = j.GetProperty("accessors").EnumerateArray().ToList();
        var views = j.GetProperty("bufferViews").EnumerateArray().ToList();
        var materials = j.TryGetProperty("materials", out var ms) ? ms.EnumerateArray().Select(Material).ToList() : new List<Material>();
        var meshes = j.GetProperty("meshes").EnumerateArray().ToList();
        var nodes = j.GetProperty("nodes").EnumerateArray().ToList();
        var cache = new Dictionary<int, Model3DGroup>();

        (int At, int Count, int Stride) View(int accessor, int size)
        {
            var a = accessors[accessor];
            var v = views[a.GetProperty("bufferView").GetInt32()];
            int at = binAt + (v.TryGetProperty("byteOffset", out var o) ? o.GetInt32() : 0) + (a.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0);
            int stride = v.TryGetProperty("byteStride", out var s) ? s.GetInt32() : size;
            return (at, a.GetProperty("count").GetInt32(), stride);
        }
        List<Point3D> Points(int accessor)
        {
            var (at, n, stride) = View(accessor, 12);
            var list = new List<Point3D>(n);
            for (int i = 0; i < n; i++) { int k = at + i * stride; list.Add(new Point3D(BitConverter.ToSingle(b, k), BitConverter.ToSingle(b, k + 4), BitConverter.ToSingle(b, k + 8))); }
            return list;
        }
        Model3DGroup Mesh(int index)
        {
            if (cache.TryGetValue(index, out var made)) return made;
            var group = new Model3DGroup();
            foreach (var prim in meshes[index].GetProperty("primitives").EnumerateArray())
            {
                if (prim.TryGetProperty("mode", out var mode) && mode.GetInt32() != 4) continue;   // triangles only
                var attrs = prim.GetProperty("attributes");
                var geo = new MeshGeometry3D { Positions = new Point3DCollection(Points(attrs.GetProperty("POSITION").GetInt32())) };
                if (attrs.TryGetProperty("NORMAL", out var nrm))
                    geo.Normals = new Vector3DCollection(Points(nrm.GetInt32()).Select(p => new Vector3D(p.X, p.Y, p.Z)));
                if (prim.TryGetProperty("indices", out var ix))
                {
                    int type = accessors[ix.GetInt32()].GetProperty("componentType").GetInt32();
                    var (at, n, _) = View(ix.GetInt32(), type == 5125 ? 4 : type == 5123 ? 2 : 1);
                    var idx = new Int32Collection(n);
                    for (int i = 0; i < n; i++)
                        idx.Add(type == 5125 ? (int)BitConverter.ToUInt32(b, at + i * 4) : type == 5123 ? BitConverter.ToUInt16(b, at + i * 2) : b[at + i]);
                    geo.TriangleIndices = idx;
                }
                geo.Freeze();
                var m = prim.TryGetProperty("material", out var mi) && mi.GetInt32() < materials.Count ? materials[mi.GetInt32()] : Material(default);
                group.Children.Add(new GeometryModel3D(geo, m) { BackMaterial = m });
            }
            return cache[index] = group;
        }
        Model3D Node(int index)
        {
            var n = nodes[index];
            var g = new Model3DGroup();
            if (n.TryGetProperty("mesh", out var mesh)) g.Children.Add(Mesh(mesh.GetInt32()));
            if (n.TryGetProperty("children", out var kids)) foreach (var k in kids.EnumerateArray()) g.Children.Add(Node(k.GetInt32()));
            g.Transform = Placement(n);
            return g;
        }

        var root = new Model3DGroup();
        var scene = j.TryGetProperty("scenes", out var scenes) ? scenes[j.TryGetProperty("scene", out var si) ? si.GetInt32() : 0] : default;
        var tops = scene.ValueKind == JsonValueKind.Object && scene.TryGetProperty("nodes", out var sn)
            ? sn.EnumerateArray().Select(x => x.GetInt32()).ToList() : Enumerable.Range(0, nodes.Count).ToList();
        foreach (var t in tops) root.Children.Add(Node(t));
        root.Freeze();
        return root;
    }

    static Transform3D Placement(JsonElement n)
    {
        double[] F(string name, params double[] d) => n.TryGetProperty(name, out var a) ? a.EnumerateArray().Select(x => x.GetDouble()).ToArray() : d;
        if (n.TryGetProperty("matrix", out _))
        {
            var m = F("matrix");   // column-major
            return new MatrixTransform3D(new Matrix3D(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]));
        }
        var s = F("scale", 1, 1, 1); var r = F("rotation", 0, 0, 0, 1); var t = F("translation", 0, 0, 0);
        var g = new Transform3DGroup();
        g.Children.Add(new ScaleTransform3D(s[0], s[1], s[2]));
        g.Children.Add(new RotateTransform3D(new QuaternionRotation3D(new Quaternion(r[0], r[1], r[2], r[3]))));
        g.Children.Add(new TranslateTransform3D(t[0], t[1], t[2]));
        return g;
    }

    /// glTF colours are linear: WPF wants them as they look (sRGB).
    static byte Srgb(double c) => (byte)Math.Round(255 * Math.Pow(Math.Clamp(c, 0, 1), 1 / 2.2));

    static Material Material(JsonElement m)
    {
        double[] color = { 0.8, 0.8, 0.8, 1 };
        double metallic = 0, rough = 0.5;
        double[]? glow = null;
        if (m.ValueKind == JsonValueKind.Object)
        {
            if (m.TryGetProperty("pbrMetallicRoughness", out var pbr))
            {
                if (pbr.TryGetProperty("baseColorFactor", out var c)) color = c.EnumerateArray().Select(x => x.GetDouble()).ToArray();
                if (pbr.TryGetProperty("metallicFactor", out var mf)) metallic = mf.GetDouble();
                if (pbr.TryGetProperty("roughnessFactor", out var rf)) rough = rf.GetDouble();
            }
            if (m.TryGetProperty("emissiveFactor", out var e)) glow = e.EnumerateArray().Select(x => x.GetDouble()).ToArray();
        }
        var a = (byte)Math.Round(255 * Math.Clamp(color.Length > 3 ? color[3] : 1, 0, 1));
        var g = new MaterialGroup();
        g.Children.Add(new DiffuseMaterial(new SolidColorBrush(Color.FromArgb(a, Srgb(color[0]), Srgb(color[1]), Srgb(color[2])))));
        // shine: stronger and tighter the smoother it is; metals take their own colour
        byte shine = (byte)Math.Round(255 * (1 - rough) * (0.35 + 0.5 * metallic));
        if (shine > 8)
        {
            var sc = metallic > 0.5 ? Color.FromRgb((byte)(shine * Srgb(color[0]) / 255), (byte)(shine * Srgb(color[1]) / 255), (byte)(shine * Srgb(color[2]) / 255))
                                    : Color.FromRgb(shine, shine, shine);
            g.Children.Add(new SpecularMaterial(new SolidColorBrush(sc), 10 + 80 * (1 - rough)));
        }
        if (glow is { Length: >= 3 } && glow.Any(x => x > 0.01))
            g.Children.Add(new EmissiveMaterial(new SolidColorBrush(Color.FromRgb(Srgb(glow[0]), Srgb(glow[1]), Srgb(glow[2])))));
        g.Freeze();
        return g;
    }
}
