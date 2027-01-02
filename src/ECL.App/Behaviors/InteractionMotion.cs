// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Ecl.App.Services;

namespace Ecl.App.Behaviors;

/// <summary>
/// 按钮按下的轻量缩放反馈。动效只改变 RenderTransform，不等待动画完成才执行命令；
/// Windows 减少动画偏好开启时立即跳到终态。键盘 Space/Enter 与鼠标共用同一状态。
/// </summary>
public static class InteractionMotion
{
    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State",
        typeof(MotionState),
        typeof(InteractionMotion),
        new PropertyMetadata(null));

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled",
        typeof(bool),
        typeof(InteractionMotion),
        new PropertyMetadata(false, OnIsEnabledChanged));

    public static void SetIsEnabled(DependencyObject element, bool value) =>
        element.SetValue(IsEnabledProperty, value);

    public static bool GetIsEnabled(DependencyObject element) =>
        (bool)element.GetValue(IsEnabledProperty);

    private static void OnIsEnabledChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not Control control)
        {
            return;
        }

        if (args.NewValue is true)
        {
            if (control.GetValue(StateProperty) is MotionState)
            {
                return;
            }

            if (control.RenderTransform is not null &&
                control.RenderTransform is not ScaleTransform { ScaleX: 1, ScaleY: 1 } &&
                control.RenderTransform is not MatrixTransform { Matrix: { IsIdentity: true } })
            {
                // 页面自定义了 RenderTransform 时不要覆盖其布局/动画语义。
                return;
            }

            var scale = new ScaleTransform(1, 1);
            control.RenderTransform = scale;
            control.RenderTransformOrigin = new Point(0.5, 0.5);
            var state = new MotionState(control, scale);
            control.SetValue(StateProperty, state);
            state.Attach();
        }
        else if (control.GetValue(StateProperty) is MotionState state)
        {
            state.Detach();
            control.ClearValue(StateProperty);
        }
    }

    public static readonly DependencyProperty RotateOnDropDownProperty = DependencyProperty.RegisterAttached(
        "RotateOnDropDown",
        typeof(bool),
        typeof(InteractionMotion),
        new PropertyMetadata(false, OnRotateOnDropDownChanged));

    public static void SetRotateOnDropDown(DependencyObject element, bool value) =>
        element.SetValue(RotateOnDropDownProperty, value);

    public static bool GetRotateOnDropDown(DependencyObject element) =>
        (bool)element.GetValue(RotateOnDropDownProperty);

    private static readonly DependencyProperty DropDownStateProperty = DependencyProperty.RegisterAttached(
        "DropDownState",
        typeof(DropDownArrowState),
        typeof(InteractionMotion),
        new PropertyMetadata(null));

    private static void OnRotateOnDropDownChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not FrameworkElement arrow)
        {
            return;
        }

        if (args.NewValue is true)
        {
            if (arrow.GetValue(DropDownStateProperty) is DropDownArrowState)
            {
                return;
            }

            if (arrow.RenderTransform is not RotateTransform rotate || rotate.IsFrozen)
            {
                rotate = new RotateTransform(0);
                arrow.RenderTransform = rotate;
                arrow.RenderTransformOrigin = new Point(0.5, 0.5);
            }

            var state = new DropDownArrowState(arrow, rotate);
            arrow.SetValue(DropDownStateProperty, state);
            state.Attach();
        }
        else if (arrow.GetValue(DropDownStateProperty) is DropDownArrowState state)
        {
            state.Detach();
            arrow.ClearValue(DropDownStateProperty);
        }
    }

    private sealed class DropDownArrowState(FrameworkElement arrow, RotateTransform rotate)
    {
        private ComboBox? _comboBox;
        private RotateTransform _rotate = rotate;

        public void Attach()
        {
            arrow.Loaded += OnLoaded;
            arrow.Unloaded += OnUnloaded;
            TryHookComboBox();
        }

        public void Detach()
        {
            arrow.Loaded -= OnLoaded;
            arrow.Unloaded -= OnUnloaded;
            UnhookComboBox();
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => TryHookComboBox();

        private void OnUnloaded(object sender, RoutedEventArgs e) => UnhookComboBox();

        private void TryHookComboBox()
        {
            if (_comboBox is not null)
            {
                return;
            }

            if (arrow.TemplatedParent is ComboBox comboBox)
            {
                _comboBox = comboBox;
                _comboBox.DropDownOpened += OnDropDownOpened;
                _comboBox.DropDownClosed += OnDropDownClosed;
                Animate(_comboBox.IsDropDownOpen ? 180 : 0, TimeSpan.Zero);
            }
        }

        private void UnhookComboBox()
        {
            if (_comboBox is null)
            {
                return;
            }

            _comboBox.DropDownOpened -= OnDropDownOpened;
            _comboBox.DropDownClosed -= OnDropDownClosed;
            _comboBox = null;
        }

        private void OnDropDownOpened(object? sender, EventArgs e) => Animate(180, MotionSettings.Fast);

        private void OnDropDownClosed(object? sender, EventArgs e) => Animate(0, MotionSettings.Fast);

        private void Animate(double angle, TimeSpan duration)
        {
            if (_rotate.IsFrozen)
            {
                _rotate = new RotateTransform(angle);
                arrow.RenderTransform = _rotate;
                arrow.RenderTransformOrigin = new Point(0.5, 0.5);
                return;
            }

            if (duration <= TimeSpan.Zero)
            {
                _rotate.BeginAnimation(RotateTransform.AngleProperty, null);
                _rotate.Angle = angle;
                return;
            }

            var animation = new DoubleAnimation(angle, new Duration(duration))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.HoldEnd,
            };
            _rotate.BeginAnimation(RotateTransform.AngleProperty, animation, HandoffBehavior.SnapshotAndReplace);
        }
    }

    private sealed class MotionState(Control control, ScaleTransform scale)
    {
        private bool _pressed;
        private ScaleTransform _scale = scale;

        public void Attach()
        {
            control.PreviewMouseLeftButtonDown += OnMouseDown;
            control.PreviewMouseLeftButtonUp += OnMouseUp;
            control.MouseLeave += OnMouseLeave;
            control.PreviewKeyDown += OnKeyDown;
            control.PreviewKeyUp += OnKeyUp;
            control.LostKeyboardFocus += OnLostFocus;
        }

        public void Detach()
        {
            control.PreviewMouseLeftButtonDown -= OnMouseDown;
            control.PreviewMouseLeftButtonUp -= OnMouseUp;
            control.MouseLeave -= OnMouseLeave;
            control.PreviewKeyDown -= OnKeyDown;
            control.PreviewKeyUp -= OnKeyUp;
            control.LostKeyboardFocus -= OnLostFocus;
            if (_scale.IsFrozen)
            {
                _scale = new ScaleTransform(1, 1);
                control.RenderTransform = _scale;
                control.RenderTransformOrigin = new Point(0.5, 0.5);
            }
            else
            {
                _scale.ScaleX = 1;
                _scale.ScaleY = 1;
            }
        }

        private void OnMouseDown(object sender, MouseButtonEventArgs args)
        {
            if (args.ChangedButton == MouseButton.Left)
            {
                Press();
            }
        }

        private void OnMouseUp(object sender, MouseButtonEventArgs args)
        {
            if (args.ChangedButton == MouseButton.Left)
            {
                Release();
            }
        }

        private void OnMouseLeave(object sender, MouseEventArgs args) => Release();

        private void OnKeyDown(object sender, KeyEventArgs args)
        {
            if (args.Key is Key.Space or Key.Enter)
            {
                Press();
            }
        }

        private void OnKeyUp(object sender, KeyEventArgs args)
        {
            if (args.Key is Key.Space or Key.Enter)
            {
                Release();
            }
        }

        private void OnLostFocus(object sender, KeyboardFocusChangedEventArgs args) => Release();

        private void Press()
        {
            if (_pressed || !control.IsEnabled)
            {
                return;
            }

            _pressed = true;
            Animate(0.97, MotionSettings.Instant);
        }

        private void Release()
        {
            if (!_pressed)
            {
                return;
            }

            _pressed = false;
            Animate(1, MotionSettings.Fast);
        }

        private void Animate(double target, TimeSpan duration)
        {
            if (_scale.IsFrozen)
            {
                _scale = new ScaleTransform(target, target);
                control.RenderTransform = _scale;
                control.RenderTransformOrigin = new Point(0.5, 0.5);
                return;
            }

            if (duration <= TimeSpan.Zero)
            {
                _scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                _scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                _scale.ScaleX = target;
                _scale.ScaleY = target;
                return;
            }

            var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
            var animation = new DoubleAnimation(target, new Duration(duration))
            {
                EasingFunction = easing,
                FillBehavior = FillBehavior.HoldEnd,
            };
            _scale.BeginAnimation(ScaleTransform.ScaleXProperty, animation, HandoffBehavior.SnapshotAndReplace);
            _scale.BeginAnimation(ScaleTransform.ScaleYProperty, animation, HandoffBehavior.SnapshotAndReplace);
        }
    }
}
