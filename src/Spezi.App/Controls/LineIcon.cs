using System.Windows;
using System.Windows.Media;

namespace Spezi.App;

// A thin line symbol on a 24 x 24 grid that takes the text color of the button around it.
public sealed class LineIcon : FrameworkElement
{
    public static readonly DependencyProperty DataProperty = DependencyProperty.Register(nameof(Data), typeof(Geometry), typeof(LineIcon), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty FilledProperty = DependencyProperty.Register(nameof(Filled), typeof(bool), typeof(LineIcon), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty StruckProperty = DependencyProperty.Register(nameof(Struck), typeof(bool), typeof(LineIcon), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ForegroundProperty = System.Windows.Documents.TextElement.ForegroundProperty.AddOwner(typeof(LineIcon),
        new FrameworkPropertyMetadata(System.Windows.Media.Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.Inherits));

    public Geometry? Data { get => (Geometry?)GetValue(DataProperty); set => SetValue(DataProperty, value); }
    public bool Filled { get => (bool)GetValue(FilledProperty); set => SetValue(FilledProperty, value); }
    public bool Struck { get => (bool)GetValue(StruckProperty); set => SetValue(StruckProperty, value); }
    public double Thickness { get; set; } = 1.5;

    protected override void OnRender(DrawingContext context)
    {
        if (Data == null) return;
        var brush = (System.Windows.Media.Brush)GetValue(ForegroundProperty);
        var pen = new System.Windows.Media.Pen(brush, Thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        context.PushTransform(new ScaleTransform(ActualWidth / 24, ActualHeight / 24));
        context.DrawGeometry(Filled ? brush : null, pen, Data);
        if (Struck) context.DrawLine(pen, new System.Windows.Point(4, 4), new System.Windows.Point(20, 20));
        context.Pop();
    }
}
