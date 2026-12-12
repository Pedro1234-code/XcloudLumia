using System;
using System.Collections.Generic;
using Windows.Devices.Input;
using Windows.Foundation;
using Windows.Gaming.Input;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;

namespace GreenVitaUwp
{
    public sealed partial class VirtualGamepad : UserControl
    {
        private struct Contact
        {
            public Border Target;
            public GamepadButtons Buttons;
            public double X;
            public double Y;
        }

        private readonly Dictionary<uint, Contact> contacts = new Dictionary<uint, Contact>(10);
        private readonly List<Border> targets = new List<Border>(15);
        private GamepadReading lastReading;
        private bool centerPadBelow;
        internal event Action<GamepadReading, GamepadButtons, bool, bool> ReadingChanged;

        public VirtualGamepad()
        {
            InitializeComponent();
            RegisterTargets(LeftPad.Children);
            RegisterTargets(RightPad.Children);
            RegisterTargets(CenterPad.Children);
        }

        private void RegisterTargets(UIElementCollection children)
        {
            foreach (var element in children)
            {
                if (!(element is Border target)) continue;
                targets.Add(target);
                target.PointerPressed += Pressed;
                target.PointerMoved += Moved;
                target.PointerReleased += Released;
                target.PointerCanceled += Canceled;
                target.PointerCaptureLost += Canceled;
            }
        }

        private void OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            var size = e.NewSize;
            var centerWidth = CenterPad.Width + CenterPadHost.Margin.Left + CenterPadHost.Margin.Right;
            var centerHeight = CenterPad.Height + CenterPadHost.Margin.Top + CenterPadHost.Margin.Bottom;
            var sideWidth = size.Width / 2 - LeftPadHost.Margin.Right;
            var besideScale = Math.Min((sideWidth - centerWidth / 2) / LeftPad.Width, size.Height / LeftPad.Height);
            var belowScale = Math.Min(sideWidth / LeftPad.Width, (size.Height - centerHeight) / LeftPad.Height);
            // Keep View and Menu between the sticks unless moving them improves touch target size.
            var placeBelow = Math.Min(1, belowScale) > Math.Min(1, besideScale) + 0.04;
            if (placeBelow == centerPadBelow) return;
            centerPadBelow = placeBelow;
            Grid.SetRow(CenterPadHost, placeBelow ? 1 : 0);
            Grid.SetColumn(CenterPadHost, placeBelow ? 0 : 1);
            Grid.SetColumnSpan(CenterPadHost, placeBelow ? 3 : 1);
        }

        internal void Reset()
        {
            contacts.Clear();
            foreach (var target in targets)
            {
                target.Opacity = 1;
                target.ReleasePointerCaptures();
            }
            LeftKnob.X = LeftKnob.Y = RightKnob.X = RightKnob.Y = 0;
            lastReading = default(GamepadReading);
            ReadingChanged?.Invoke(default(GamepadReading), GamepadButtons.None, false, false);
        }

        private void Pressed(object sender, PointerRoutedEventArgs e)
        {
            var target = (Border)sender;
            if (contacts.ContainsKey(e.Pointer.PointerId)) return;
            var point = e.GetCurrentPoint(target);
            if (e.Pointer.PointerDeviceType != PointerDeviceType.Touch && !point.Properties.IsLeftButtonPressed) return;
            foreach (var active in contacts.Values)
                if (active.Target == target) return;
            if (!target.CapturePointer(e.Pointer)) return;
            contacts[e.Pointer.PointerId] = ReadContact(target, point.Position);
            target.Opacity = 0.76;
            Publish();
            e.Handled = true;
        }

        private void Moved(object sender, PointerRoutedEventArgs e)
        {
            if (!contacts.TryGetValue(e.Pointer.PointerId, out var contact)) return;
            var target = contact.Target;
            var point = e.GetCurrentPoint(target);
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !point.Properties.IsLeftButtonPressed)
            {
                EndContact(e, false);
                return;
            }
            if (target != LeftStick && target != RightStick && target != DPad) return;
            contacts[e.Pointer.PointerId] = ReadContact(target, point.Position);
            Publish();
            e.Handled = true;
        }

        private void Released(object sender, PointerRoutedEventArgs e) => EndContact(e, false);

        private void Canceled(object sender, PointerRoutedEventArgs e) => EndContact(e, true);

        private void EndContact(PointerRoutedEventArgs e, bool canceled)
        {
            if (!contacts.TryGetValue(e.Pointer.PointerId, out var contact)) return;
            contacts.Remove(e.Pointer.PointerId);
            contact.Target.Opacity = 1;
            contact.Target.ReleasePointerCapture(e.Pointer);
            var canceledButtons = GamepadButtons.None;
            if (canceled)
                canceledButtons = contact.Target == DPad
                    ? GamepadButtons.DPadUp | GamepadButtons.DPadDown | GamepadButtons.DPadLeft | GamepadButtons.DPadRight
                    : contact.Buttons;
            Publish(canceledButtons,
                canceled && contact.Target == LeftTriggerPad, canceled && contact.Target == RightTriggerPad);
            e.Handled = true;
        }

        private Contact ReadContact(Border target, Point position)
        {
            var contact = new Contact { Target = target };
            if (target == LeftStick || target == RightStick || target == DPad)
            {
                var radius = Math.Max(1, Math.Min(target.ActualWidth, target.ActualHeight) / 2);
                var x = (position.X - target.ActualWidth / 2) / radius;
                var y = (target.ActualHeight / 2 - position.Y) / radius;
                var length = Math.Sqrt(x * x + y * y);
                if (target == DPad)
                {
                    if (length < 0.28) return contact;
                    var cutoff = length * 0.383;
                    if (x > cutoff) contact.Buttons |= GamepadButtons.DPadRight;
                    if (x < -cutoff) contact.Buttons |= GamepadButtons.DPadLeft;
                    if (y > cutoff) contact.Buttons |= GamepadButtons.DPadUp;
                    if (y < -cutoff) contact.Buttons |= GamepadButtons.DPadDown;
                }
                else if (length > 0.12)
                {
                    var factor = Math.Min(1, (length - 0.12) / 0.88) / length;
                    contact.X = x * factor;
                    contact.Y = y * factor;
                }
            }
            else if (target.Tag is string tag && Enum.TryParse(tag, out GamepadButtons button))
            {
                contact.Buttons = button;
            }
            return contact;
        }

        private void Publish(GamepadButtons canceledButtons = GamepadButtons.None, bool canceledLeft = false, bool canceledRight = false)
        {
            var reading = default(GamepadReading);
            foreach (var contact in contacts.Values)
            {
                reading.Buttons |= contact.Buttons;
                if (contact.Target == LeftStick)
                {
                    reading.LeftThumbstickX = contact.X;
                    reading.LeftThumbstickY = contact.Y;
                }
                else if (contact.Target == RightStick)
                {
                    reading.RightThumbstickX = contact.X;
                    reading.RightThumbstickY = contact.Y;
                }
                else if (contact.Target == LeftTriggerPad) reading.LeftTrigger = 1;
                else if (contact.Target == RightTriggerPad) reading.RightTrigger = 1;
            }
            var leftChanged = reading.LeftThumbstickX != lastReading.LeftThumbstickX ||
                reading.LeftThumbstickY != lastReading.LeftThumbstickY;
            var rightChanged = reading.RightThumbstickX != lastReading.RightThumbstickX ||
                reading.RightThumbstickY != lastReading.RightThumbstickY;
            if (!leftChanged && !rightChanged && reading.Buttons == lastReading.Buttons &&
                reading.LeftTrigger == lastReading.LeftTrigger && reading.RightTrigger == lastReading.RightTrigger &&
                canceledButtons == GamepadButtons.None && !canceledLeft && !canceledRight) return;
            if (leftChanged)
            {
                LeftKnob.X = reading.LeftThumbstickX * 22;
                LeftKnob.Y = -reading.LeftThumbstickY * 22;
            }
            if (rightChanged)
            {
                RightKnob.X = reading.RightThumbstickX * 18;
                RightKnob.Y = -reading.RightThumbstickY * 18;
            }
            lastReading = reading;
            ReadingChanged?.Invoke(reading, canceledButtons, canceledLeft, canceledRight);
        }
    }
}
