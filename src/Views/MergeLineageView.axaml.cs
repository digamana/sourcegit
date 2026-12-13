using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace SourceGit.Views
{
    public partial class MergeLineageView : UserControl
    {
        public static readonly FuncValueConverter<bool, double> DimConverter =
            new(dimmed => dimmed ? 0.5 : 1.0);

        public MergeLineageView()
        {
            InitializeComponent();
        }

        private void OnLocateClicked(object sender, RoutedEventArgs e)
        {
            if (DataContext is ViewModels.MergeLineage vm && sender is Button { DataContext: ViewModels.LineageNode node })
                vm.LocateCommit(node);

            e.Handled = true;
        }

        private void OnTreeContextRequested(object sender, ContextRequestedEventArgs e)
        {
            if (DataContext is not ViewModels.MergeLineage vm)
                return;

            var node = FindNode(e.Source);
            if (node?.Commit == null)
                return;

            var locate = new MenuItem();
            locate.Header = App.Text("Lineage.Locate");
            locate.Icon = this.CreateMenuIcon("Icons.Target");
            locate.Click += (_, ev) =>
            {
                vm.LocateCommit(node);
                ev.Handled = true;
            };

            var copySHA = new MenuItem();
            copySHA.Header = App.Text("SHALinkCM.CopySHA");
            copySHA.Icon = this.CreateMenuIcon("Icons.Copy");
            copySHA.Click += async (_, ev) =>
            {
                await this.CopyTextAsync(node.Commit.SHA);
                ev.Handled = true;
            };

            var menu = new ContextMenu();
            menu.Items.Add(locate);
            menu.Items.Add(copySHA);
            menu.Open(sender as Control);
            e.Handled = true;
        }

        private void OnTreeDoubleTapped(object sender, TappedEventArgs e)
        {
            if (DataContext is not ViewModels.MergeLineage vm)
                return;

            // Double-clicking a commit row locates it; other rows keep the default expand/collapse behavior.
            var node = FindNode(e.Source);
            if (node is { IsCommit: true })
            {
                vm.LocateCommit(node);
                e.Handled = true;
            }
        }

        private static ViewModels.LineageNode FindNode(object source)
        {
            if (source is not Visual visual)
                return null;

            var item = visual as TreeViewItem ?? visual.FindAncestorOfType<TreeViewItem>();
            return item?.DataContext as ViewModels.LineageNode;
        }
    }
}
