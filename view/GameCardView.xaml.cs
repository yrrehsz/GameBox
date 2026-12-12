using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using GameBox.Library;

namespace GameBox.Views
{
    public partial class GameCardView : UserControl
    {
        private static readonly CubicEase HighlightEaseOut = CreateFrozenEaseOut();

        public static readonly DependencyProperty IsControllerSelectedProperty =
            DependencyProperty.Register(
                nameof(IsControllerSelected),
                typeof(bool),
                typeof(GameCardView),
                new PropertyMetadata(false, OnIsControllerSelectedChanged));

        public static readonly DependencyProperty ShowGamepadBadgesProperty =
            DependencyProperty.Register(
                nameof(ShowGamepadBadges),
                typeof(bool),
                typeof(GameCardView),
                new PropertyMetadata(false));

        public static readonly DependencyProperty PrimaryStopHoldProgressProperty =
            DependencyProperty.Register(
                nameof(PrimaryStopHoldProgress),
                typeof(double),
                typeof(GameCardView),
                new PropertyMetadata(0.0));

        public static readonly DependencyProperty SecondaryStopHoldProgressProperty =
            DependencyProperty.Register(
                nameof(SecondaryStopHoldProgress),
                typeof(double),
                typeof(GameCardView),
                new PropertyMetadata(0.0));

        // Routed events bubble up to LibraryGridView, keeping XAML wiring simple.
        public static readonly RoutedEvent PlayGameEvent =
            EventManager.RegisterRoutedEvent(nameof(PlayGame), RoutingStrategy.Bubble,
                typeof(GameEventHandler), typeof(GameCardView));

        public static readonly RoutedEvent PlayModdedEvent =
            EventManager.RegisterRoutedEvent(nameof(PlayModded), RoutingStrategy.Bubble,
                typeof(GameEventHandler), typeof(GameCardView));

        public static readonly RoutedEvent GameInfoEvent =
            EventManager.RegisterRoutedEvent(nameof(GameInfo), RoutingStrategy.Bubble,
                typeof(GameEventHandler), typeof(GameCardView));

        public static readonly RoutedEvent StopGameEvent =
            EventManager.RegisterRoutedEvent(nameof(StopGame), RoutingStrategy.Bubble,
                typeof(GameEventHandler), typeof(GameCardView));

        public event GameEventHandler PlayGame   { add => AddHandler(PlayGameEvent,   value); remove => RemoveHandler(PlayGameEvent,   value); }
        public event GameEventHandler PlayModded { add => AddHandler(PlayModdedEvent, value); remove => RemoveHandler(PlayModdedEvent, value); }
        public event GameEventHandler GameInfo   { add => AddHandler(GameInfoEvent,   value); remove => RemoveHandler(GameInfoEvent,   value); }
        public event GameEventHandler StopGame   { add => AddHandler(StopGameEvent,   value); remove => RemoveHandler(StopGameEvent,   value); }

        private bool? _lastHighlighted;
        private bool? _lastSelectionRing;
        private RotateTransform? _platinumRingTransform;

        public bool IsControllerSelected
        {
            get => (bool)GetValue(IsControllerSelectedProperty);
            set => SetValue(IsControllerSelectedProperty, value);
        }

        public bool ShowGamepadBadges
        {
            get => (bool)GetValue(ShowGamepadBadgesProperty);
            set => SetValue(ShowGamepadBadgesProperty, value);
        }

        public double PrimaryStopHoldProgress
        {
            get => (double)GetValue(PrimaryStopHoldProgressProperty);
            set => SetValue(PrimaryStopHoldProgressProperty, value);
        }

        public double SecondaryStopHoldProgress
        {
            get => (double)GetValue(SecondaryStopHoldProgressProperty);
            set => SetValue(SecondaryStopHoldProgressProperty, value);
        }

        public void BeginStopHold(bool isSecondary, int durationMs)
        {
            DependencyProperty prop = isSecondary
                ? SecondaryStopHoldProgressProperty
                : PrimaryStopHoldProgressProperty;

            BeginAnimation(prop, new DoubleAnimation
            {
                From = 0.0,
                To = 1.0,
                Duration = TimeSpan.FromMilliseconds(durationMs),
                FillBehavior = FillBehavior.HoldEnd
            });
        }

        public void CancelStopHold(bool instant = false)
        {
            ResetHoldProperty(PrimaryStopHoldProgressProperty, instant);
            ResetHoldProperty(SecondaryStopHoldProgressProperty, instant);
        }

        private void ResetHoldProperty(DependencyProperty prop, bool instant)
        {
            if (instant || (double)GetValue(prop) <= 0.001)
            {
                BeginAnimation(prop, null);
                SetValue(prop, 0.0);
                return;
            }

            BeginAnimation(prop, new DoubleAnimation
            {
                To = 0.0,
                Duration = TimeSpan.FromMilliseconds(130),
                EasingFunction = HighlightEaseOut,
                FillBehavior = FillBehavior.Stop
            });
            SetValue(prop, 0.0);
        }

        public GameCardView()
        {
            InitializeComponent();
        }

        public void TriggerPlayGame()
        {
            if (DataContext is UnifiedGame game && !game.IsAnyGameRunning && game.ActionType == GameActionType.Executable)
            {
                RaiseEvent(new GameRoutedEventArgs(PlayGameEvent, this, game));
            }
        }

        public void TriggerPlayModded()
        {
            if (DataContext is UnifiedGame game && !game.IsAnyGameRunning && !string.IsNullOrEmpty(game.ModLaunchCommand))
            {
                RaiseEvent(new GameRoutedEventArgs(PlayModdedEvent, this, game));
            }
        }

        public void TriggerGameInfo() => RaiseGameAction(GameInfoEvent);

        private void RaiseGameAction(RoutedEvent routedEvent)
        {
            if (DataContext is UnifiedGame game)
            {
                RaiseEvent(new GameRoutedEventArgs(routedEvent, this, game));
            }
        }

        private void BtnPlayGame_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not UnifiedGame game) return;
            if (game.IsPrimaryRunning)
                RaiseEvent(new GameRoutedEventArgs(StopGameEvent, this, game));
            else if (!game.IsAnyGameRunning)
                RaiseEvent(new GameRoutedEventArgs(PlayGameEvent, this, game));
        }

        private void BtnPlayModded_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not UnifiedGame game) return;
            if (game.IsSecondaryRunning)
                RaiseEvent(new GameRoutedEventArgs(StopGameEvent, this, game));
            else if (!game.IsAnyGameRunning)
                RaiseEvent(new GameRoutedEventArgs(PlayModdedEvent, this, game));
        }

        private void BtnGameInfo_Click(object sender, RoutedEventArgs e) => RaiseGameAction(GameInfoEvent);

        private void CardBorder_MouseEnter(object sender, MouseEventArgs e) => UpdateHighlightVisualState();
        private void CardBorder_MouseLeave(object sender, MouseEventArgs e) => UpdateHighlightVisualState();

        /// <summary>
        /// Tracks mouse position over the card and shifts the glossy sheen rectangle
        /// so it follows the cursor, creating a dynamic light-reflection effect.
        /// </summary>
        private void CardBorder_MouseMove(object sender, MouseEventArgs e)
        {
            if (sender is not Border cardBorder || cardBorder.ActualWidth <= 0 || cardBorder.ActualHeight <= 0)
                return;

            Point pos = e.GetPosition(cardBorder);
            double normX = pos.X / cardBorder.ActualWidth;
            double normY = pos.Y / cardBorder.ActualHeight;

            GlossTranslate.X = (normX - 0.5) * 60;
            GlossTranslate.Y = normY * 190;
        }

        private static void OnIsControllerSelectedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is GameCardView card)
            {
                if (!card.IsControllerSelected)
                {
                    card.CancelStopHold(instant: true);
                }
                card.UpdateHighlightVisualState();
            }
        }

        private void UpdateHighlightVisualState()
        {
            bool isMouseOver = CardBorder.IsMouseOver;
            bool isSelected = IsControllerSelected;
            bool isHighlighted = isMouseOver || isSelected;

            if (_lastHighlighted != isHighlighted)
            {
                _lastHighlighted = isHighlighted;

                int transformMs = isHighlighted ? 180 : 200;
                double targetScale = isHighlighted ? 1.05 : 1.0;

                AnimateDouble(CardScale, ScaleTransform.ScaleXProperty, targetScale, transformMs, useEaseOut: true);
                AnimateDouble(CardScale, ScaleTransform.ScaleYProperty, targetScale, transformMs, useEaseOut: true);
                AnimateDouble(CardTranslate, TranslateTransform.YProperty, isHighlighted ? -4.0 : 0.0, transformMs, useEaseOut: true);
                AnimateDouble(GlossyOverlay, OpacityProperty, isHighlighted ? 1.0 : 0.0, isHighlighted ? 150 : 250);

                if (isHighlighted)
                {
                    ActionOverlayBar.Visibility = Visibility.Visible;
                    ActionOverlayBar.IsHitTestVisible = true;
                    AnimateDouble(ActionOverlayBar, OpacityProperty, 1.0, 160);
                }
                else
                {
                    ActionOverlayBar.IsHitTestVisible = false;
                    var fadeOut = new DoubleAnimation
                    {
                        To = 0.0,
                        Duration = TimeSpan.FromMilliseconds(180)
                    };
                    fadeOut.Completed += (_, _) =>
                    {
                        if (_lastHighlighted == false)
                        {
                            ActionOverlayBar.Visibility = Visibility.Collapsed;
                        }
                    };
                    ActionOverlayBar.BeginAnimation(OpacityProperty, fadeOut);
                }

                if (isSelected && !isMouseOver)
                {
                    GlossTranslate.X = 0;
                    GlossTranslate.Y = 80;
                }
            }

            if (_lastSelectionRing != isSelected)
            {
                _lastSelectionRing = isSelected;
                UpdateSelectionRingBrush(isSelected);
                AnimateDouble(ControllerSelectionBorder, OpacityProperty, isSelected ? 1.0 : 0.0, isSelected ? 150 : 180);
            }
        }

        private void UpdateSelectionRingBrush(bool isSelected)
        {
            // Stop any running gold shimmer animation when deselected (zero idle CPU/GPU)
            if (_platinumRingTransform != null)
            {
                _platinumRingTransform.BeginAnimation(RotateTransform.AngleProperty, null);
                _platinumRingTransform = null;
            }

            if (isSelected && DataContext is UnifiedGame game && game.IsPlatinumed)
            {
                string brushKey = game.IsCelesteEasterEgg
                    ? "Theme_SelectionRingCelesteBrush"
                    : "Theme_SelectionRingPlatinumBrush";

                LinearGradientBrush shimmerBrush = Application.Current?.TryFindResource(brushKey) is LinearGradientBrush resBrush
                    ? resBrush.Clone()
                    : CreateFallbackPlatinumBrush();

                var rotate = new RotateTransform(0, 0.5, 0.5);
                shimmerBrush.RelativeTransform = rotate;
                ControllerSelectionBorder.BorderBrush = shimmerBrush;

                _platinumRingTransform = rotate;
                rotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation
                {
                    From = 0,
                    To = 360,
                    Duration = TimeSpan.FromMilliseconds(8200),
                    RepeatBehavior = RepeatBehavior.Forever
                });
            }
            else
            {
                ControllerSelectionBorder.SetResourceReference(Border.BorderBrushProperty, "Theme_SelectionRingBrush");
            }
        }

        private static LinearGradientBrush CreateFallbackPlatinumBrush()
        {
            var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
            brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xD4, 0x9B, 0x1A), 0.00));
            brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xFF, 0xE6, 0x80), 0.28));
            brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xFF, 0xF7, 0xCC), 0.48));
            brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xE5, 0xA9, 0x1F), 0.72));
            brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xB8, 0x80, 0x10), 1.00));
            return brush;
        }

        private static void AnimateDouble(
            IAnimatable target,
            DependencyProperty property,
            double toValue,
            int durationMs,
            bool useEaseOut = false)
        {
            var animation = new DoubleAnimation
            {
                To = toValue,
                Duration = TimeSpan.FromMilliseconds(durationMs),
                EasingFunction = useEaseOut ? HighlightEaseOut : null
            };
            target.BeginAnimation(property, animation);
        }

        private static CubicEase CreateFrozenEaseOut()
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            ease.Freeze();
            return ease;
        }
    }

    // ---------------------------------------------------------------------------
    // Routed event infrastructure for passing a UnifiedGame through the event args
    // ---------------------------------------------------------------------------

    public delegate void GameEventHandler(object sender, GameRoutedEventArgs e);

    public class GameRoutedEventArgs : RoutedEventArgs
    {
        public UnifiedGame Game { get; }

        public GameRoutedEventArgs(RoutedEvent routedEvent, object source, UnifiedGame game)
            : base(routedEvent, source)
        {
            Game = game;
        }
    }
}
