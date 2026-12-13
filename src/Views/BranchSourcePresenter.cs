using System;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace SourceGit.Views
{
    /// <summary>
    ///     Displays a source branch with the label telling how it was determined:
    ///     `main` (recorded), `main (reflog)`, `main (inferred)` in gray italic, or `Unknown` in gray.
    ///     A source branch that no longer exists gets a `(deleted)` suffix.
    /// </summary>
    public class BranchSourcePresenter : TextBlock
    {
        public static readonly StyledProperty<Models.BranchSource> SourceProperty =
            AvaloniaProperty.Register<BranchSourcePresenter, Models.BranchSource>(nameof(Source));

        public Models.BranchSource Source
        {
            get => GetValue(SourceProperty);
            set => SetValue(SourceProperty, value);
        }

        protected override Type StyleKeyOverride => typeof(TextBlock);

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);

            if (change.Property == SourceProperty)
                Refresh();
        }

        private void Refresh()
        {
            var source = Source;
            _weakForeground?.Dispose();
            _weakForeground = null;

            if (source == null)
            {
                Text = string.Empty;
                ClearValue(FontStyleProperty);
                ClearValue(ForegroundProperty);
                return;
            }

            var isWeak = source.IsUnknown || source.Kind == Models.BranchSourceKind.Inferred;
            if (isWeak)
                _weakForeground = Bind(ForegroundProperty, this.GetResourceObservable("Brush.FG2"));
            else
                ClearValue(ForegroundProperty);

            FontStyle = source.Kind == Models.BranchSourceKind.Inferred ? FontStyle.Italic : FontStyle.Normal;

            // Created from a tag: the tag name follows the source branch, e.g. `master (v1.0)`.
            var tagSuffix = string.IsNullOrEmpty(source.Tag) ? string.Empty : App.Text("BranchSource.FromTag", source.Tag);

            if (source.IsUnknown)
            {
                Text = App.Text("BranchSource.Unknown") + tagSuffix;
                return;
            }

            var name = source.Name;
            if (source.IsDeleted)
                name += App.Text("BranchSource.Deleted");
            name += tagSuffix;

            Text = source.Kind switch
            {
                Models.BranchSourceKind.Reflog => App.Text("BranchSource.ByReflog", name),
                Models.BranchSourceKind.Inferred => App.Text("BranchSource.ByInference", name),
                _ => name,
            };
        }

        private IDisposable _weakForeground = null;
    }
}
