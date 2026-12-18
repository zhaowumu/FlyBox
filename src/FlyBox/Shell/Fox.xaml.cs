using System;
using System.Windows;
using System.Windows.Controls;

namespace FlyBox;

public partial class Fox : UserControl
{
    public Fox() => InitializeComponent();

    public void Pose(double t, double bounce)
    {
        bool blink = t % 4.7 < .15 || bounce > .2;
        Smile.Visibility = blink ? Visibility.Visible : Visibility.Hidden;
        Eyes.Visibility = blink ? Visibility.Hidden : Visibility.Visible;
        Breathe.Y = Math.Sin(t * 2.5) * 2;
        Wag.Angle = Math.Sin(t * 3) * 4 - bounce * 8;
        Jump.Y = -bounce * 9;
    }
}
