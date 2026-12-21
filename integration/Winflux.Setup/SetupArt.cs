using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace Winflux.Setup
{
    internal sealed class SetupArt
    {
        readonly TranslateTransform[] dots = new TranslateTransform[2];
        readonly PathGeometry[] routes = new PathGeometry[2];
        static Color ColorOf(string value) { return (Color)ColorConverter.ConvertFromString(value); }
        static Brush Gradient(string a, string b)
        {
            return new LinearGradientBrush(ColorOf(a), ColorOf(b), 0);
        }

        internal SetupArt(Canvas host, Path logo)
        {
            var line = Geometry.Parse("M-2 25 C12 25 10 43 19 43 C26 43 25 29 32 29 S38 43 45 43 C54 43 51 21 66 21");
            var cut = line.GetWidenedPathGeometry(new Pen(Brushes.White, 6.4));
            logo.Data = Geometry.Combine(new EllipseGeometry(new Point(32,32),30,30), cut, GeometryCombineMode.Exclude, null);
            host.Background = Brushes.White;
            for (int side = 0; side < 2; side++)
            {
                bool right = side == 1;
                var layer = new Canvas { Width = 280, Height = 254 };
                if (right) layer.RenderTransform = new MatrixTransform(-1,0,0,1,608,0);
                var fade = (LinearGradientBrush)Gradient("#FFFFFFFF", "#00FFFFFF");
                fade.GradientStops.Add(new GradientStop(Colors.White,.53));
                layer.OpacityMask = fade;
                host.Children.Add(layer);
                layer.Background = new RadialGradientBrush(ColorOf("#FFF2E9"), Colors.White)
                    { Center = new Point(.02,.54), GradientOrigin = new Point(.02,.54), RadiusX = .97, RadiusY = .56 };
                var brush = (LinearGradientBrush)Gradient("#FF812F", "#00FFAF61");
                brush.GradientStops.Add(new GradientStop(ColorOf("#FF6526"),.51));
                for (int n = 0; n <= 40; n++)
                {
                    double t = .5 - .5 * Math.Cos(Math.PI * n / 40);
                    string curve = right ?
                        string.Format(CultureInfo.InvariantCulture,"M-8 {0} C55 {1} {2} {3} 143 {4} S211 {5} 275 109",
                            40+t*150,46+136*t,56+40*t,210-146*t,139-32*t,100+42*t) :
                        string.Format(CultureInfo.InvariantCulture,"M-8 {0} C{1} {2} {3} {4} 141 {5} S209 {6} 275 120",
                            72+t*114,32+48*t,151+42*t,81-32*t,178-153*t,111+18*t,147-53*t);
                    layer.Children.Add(new Path { Data=Geometry.Parse(curve), Stroke=brush, StrokeThickness=.86,
                        Opacity=.095+.16*Math.Pow((t-.5)*2,2) });
                }
                var route = PathGeometry.CreateFromGeometry(Geometry.Parse(right ?
                    "M-4 140C67 145 72 55 143 103S204 122 279 107" : "M-4 164C76 216 80 100 160 123S230 124 273 106"));
                routes[side] = route;
                layer.Children.Add(new Path { Data=route, Stroke=brush, StrokeThickness=1.12, Opacity=.74 });
                var dot = new Grid { Width=18, Height=18 };
                dot.Children.Add(new Ellipse { Fill=new SolidColorBrush(ColorOf("#24FF8844")) });
                dot.Children.Add(new Ellipse { Width=9, Height=9, Fill=new SolidColorBrush(ColorOf("#FF793D")), Stroke=Brushes.White, StrokeThickness=1.5 });
                Canvas.SetLeft(dot,-9); Canvas.SetTop(dot,-9);
                Point point, tangent;
                route.GetPointAtFractionLength(right ? .32 : .265, out point, out tangent);
                dots[side] = new TranslateTransform(point.X, point.Y);
                dot.RenderTransform = dots[side];
                layer.Children.Add(dot);
            }
        }

        internal void Animate(bool running)
        {
            for (int side=0; side<2; side++)
                for (int axis=0; axis<2; axis++)
                {
                    var animation = running && SystemParameters.ClientAreaAnimation ?
                        new DoubleAnimationUsingPath {
                            PathGeometry=routes[side], Source=axis==0?PathAnimationSource.X:PathAnimationSource.Y,
                            Duration=TimeSpan.FromSeconds(3.6), RepeatBehavior=RepeatBehavior.Forever,
                            AutoReverse=true, SpeedRatio=side==0?1:1.18
                        } : null;
                    dots[side].BeginAnimation(axis==0?TranslateTransform.XProperty:TranslateTransform.YProperty, animation);
                }
        }
    }
}
