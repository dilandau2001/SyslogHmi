using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SyslogHmi.Models;
using SyslogHmi.ViewModels;

namespace SyslogHmi.Views
{
    /// <summary>
    /// The pipeline editor: boxes on the left, the canvas in the middle and the properties on the right. Only the mouse
    /// work is here; what the boxes and arrows are is in <see cref="PipelineViewModel"/>.
    /// </summary>
    public partial class PipelineView : UserControl
    {
        private const double Grid = 10;
        private readonly DispatcherTimer _counts = new() { Interval = TimeSpan.FromSeconds(1) };
        private PipelineNodeViewModel _moving;
        private Point _grab;
        private PipelineNodeViewModel _linking;

        public PipelineView()
        {
            InitializeComponent();
            _counts.Tick += async (_, _) => { if (Model != null) await Model.RefreshCountsAsync(); };
            IsVisibleChanged += (_, _) =>
            {
                if (IsVisible) _counts.Start();
                else _counts.Stop();
            };
            // A PasswordBox cannot be bound: it is emptied for each box, and the password goes one way
            DatabaseProps.DataContextChanged += (_, _) => DatabasePasswordBox.Password = (DatabaseProps.DataContext as PipelineNodeViewModel)?.DatabasePassword ?? "";
        }

        private void DatabasePasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
        {
            if (DatabaseProps.DataContext is PipelineNodeViewModel node && node.DatabasePassword != DatabasePasswordBox.Password) node.DatabasePassword = DatabasePasswordBox.Password;
        }

        private PipelineViewModel Model => DataContext as PipelineViewModel;

        private void PaletteItem_MouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed || ((FrameworkElement)sender).DataContext is not PaletteItem item) return;
            DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(typeof(NodeKind), item.Kind), DragDropEffects.Copy);
        }

        private void Surface_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(typeof(NodeKind)) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void Surface_Drop(object sender, DragEventArgs e)
        {
            if (Model == null || e.Data.GetData(typeof(NodeKind)) is not NodeKind kind) return;
            var at = e.GetPosition(Surface);
            Model.AddNode(kind, Snap(at.X - PipelineNodeViewModel.Width / 2), Snap(at.Y - PipelineNodeViewModel.Height / 2));
            Surface.Focus();
        }

        /// <summary>A press on the empty canvas leaves nothing selected.</summary>
        private void Surface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (Model == null || e.Handled) return;
            Model.SelectedNode = null;
            Model.SelectedLink = null;
            Surface.Focus();
        }

        private void Node_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (Model == null || ((FrameworkElement)sender).DataContext is not PipelineNodeViewModel node) return;
            Model.SelectedNode = node;
            _moving = node;
            _grab = e.GetPosition(Surface) - new Vector(node.X, node.Y);
            ((UIElement)sender).CaptureMouse();
            Surface.Focus();
            e.Handled = true;
        }

        private void Node_MouseMove(object sender, MouseEventArgs e)
        {
            if (_moving == null || e.LeftButton != MouseButtonState.Pressed) return;
            var at = e.GetPosition(Surface) - (Vector)_grab;
            _moving.X = Snap(Math.Min(at.X, Surface.Width - PipelineNodeViewModel.Width));
            _moving.Y = Snap(Math.Min(at.Y, Surface.Height - PipelineNodeViewModel.Height));
        }

        private void Node_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            _moving = null;
            ((UIElement)sender).ReleaseMouseCapture();
        }

        /// <summary>From the circle on the right, an arrow follows the mouse until it is let go on another box.</summary>
        private void Output_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (((FrameworkElement)sender).DataContext is not PipelineNodeViewModel node) return;
            _linking = node;
            Surface.CaptureMouse();
            Draw(e.GetPosition(Surface));
            e.Handled = true;
        }

        private void Surface_MouseMove(object sender, MouseEventArgs e)
        {
            if (_linking != null) Draw(e.GetPosition(Surface));
        }

        private void Surface_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_linking == null) return;
            var from = _linking;
            _linking = null;
            Dragging.Data = null;
            Surface.ReleaseMouseCapture();
            if (NodeAt(e.GetPosition(Surface)) is { } to && to != from) Model?.Connect(from, to);
        }

        private void Draw(Point to) =>
            Dragging.Data = PipelineLinkViewModel.Curve(_linking.X + PipelineNodeViewModel.Width, _linking.Y + PipelineNodeViewModel.PinY, to.X, to.Y);

        /// <summary>The box under a point of the canvas: its area and a little around its circles.</summary>
        private PipelineNodeViewModel NodeAt(Point at) => Model?.Nodes.LastOrDefault(n =>
            at.X >= n.X - 12 && at.X <= n.X + PipelineNodeViewModel.Width + 12 && at.Y >= n.Y && at.Y <= n.Y + PipelineNodeViewModel.Height);

        private void Link_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (Model == null || ((FrameworkElement)sender).DataContext is not PipelineLinkViewModel link) return;
            Model.SelectedLink = link;
            Surface.Focus();
            e.Handled = true;
        }

        /// <summary>Delete removes what is selected, unless a field is being written.</summary>
        private void Root_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Delete || Keyboard.FocusedElement is TextBox or PasswordBox || Model == null) return;
            Model.Delete();
            e.Handled = true;
        }

        private static double Snap(double value) => Math.Max(0, Math.Round(value / Grid) * Grid);
    }
}
