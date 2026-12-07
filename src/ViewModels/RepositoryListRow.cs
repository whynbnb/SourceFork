using System;
using System.ComponentModel;

using CommunityToolkit.Mvvm.ComponentModel;

namespace SourceFork.ViewModels
{
    public class RepositoryListRow : ObservableObject
    {
        public bool IsGroupHeader
        {
            get;
        }

        public string GroupName
        {
            get;
        }

        public RepositoryNode Node
        {
            get;
        }

        public LauncherPage Page
        {
            get;
        }

        public bool IsSelectable
        {
            get => !IsGroupHeader;
        }

        public bool IsRepository
        {
            get => Node is { IsRepository: true };
        }

        public Models.DirtyState DirtyState
        {
            get
            {
                var state = Page?.DirtyState ?? Models.DirtyState.None;
                var status = Node?.Status;
                if (status != null)
                {
                    if (status.LocalChanges > 0)
                        state |= Models.DirtyState.HasLocalChanges;
                    if (status.IsTrackingStatusVisible)
                        state |= Models.DirtyState.HasPendingPullOrPush;
                }

                return state;
            }
        }

        public bool IsDirty
        {
            get => DirtyState != Models.DirtyState.None;
        }

        public bool HasPendingSync
        {
            get
            {
                if (Page?.DirtyState.HasFlag(Models.DirtyState.HasPendingPullOrPush) == true)
                    return true;

                return Node?.Status is { } status && status.IsTrackingStatusVisible;
            }
        }

        public bool HasUpdatedText
        {
            get => UpdatedText.Length > 0;
        }

        public string UpdatedText
        {
            get => _updatedText;
            private set => SetProperty(ref _updatedText, value);
        }

        public RepositoryListRow(string groupName)
        {
            IsGroupHeader = true;
            GroupName = groupName;
        }

        public RepositoryListRow(RepositoryNode node, LauncherPage page)
        {
            Node = node;
            Page = page;
            _updatedText = DescribeUpdatedTime(node);

            node.PropertyChanged += OnNodePropertyChanged;

            if (page != null)
                page.PropertyChanged += OnPagePropertyChanged;
        }

        public void RefreshDerived()
        {
            RefreshUpdated();
        }

        public void Detach()
        {
            if (Node != null)
                Node.PropertyChanged -= OnNodePropertyChanged;

            if (Page != null)
                Page.PropertyChanged -= OnPagePropertyChanged;
        }

        private void OnNodePropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(RepositoryNode.Status))
            {
                RefreshUpdated();
                OnPropertyChanged(nameof(DirtyState));
                OnPropertyChanged(nameof(IsDirty));
                OnPropertyChanged(nameof(HasPendingSync));
            }
        }

        private void OnPagePropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(LauncherPage.DirtyState))
            {
                OnPropertyChanged(nameof(DirtyState));
                OnPropertyChanged(nameof(IsDirty));
                OnPropertyChanged(nameof(HasPendingSync));
            }
        }

        private void RefreshUpdated()
        {
            UpdatedText = DescribeUpdatedTime(Node);
            OnPropertyChanged(nameof(HasUpdatedText));
        }

        private static string DescribeUpdatedTime(RepositoryNode node)
        {
            var timestamp = node?.Status?.LastCommitTime ?? 0;
            if (timestamp <= 0)
                return string.Empty;

            var days = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - timestamp) / 86400.0;
            if (days <= 1)
                return App.Text("Sidebar.UpdatedWithinDay");

            if (days <= 7)
                return App.Text("Sidebar.UpdatedWithinWeek");

            if (days <= 30)
                return App.Text("Sidebar.UpdatedWithinMonth");

            return App.Text("Sidebar.UpdatedLongAgo");
        }

        private string _updatedText = string.Empty;
    }

    public class RepositoryGroupRow : RepositoryListRow
    {
        public string GroupKey
        {
            get;
        }

        public bool IsExpanded
        {
            get => _isExpanded;
            private set
            {
                if (SetProperty(ref _isExpanded, value))
                    OnPropertyChanged(nameof(IsCollapsed));
            }
        }

        public bool IsCollapsed
        {
            get => !_isExpanded;
        }

        public int Count
        {
            get;
        }

        public string CountText
        {
            get;
        }

        public RepositoryGroupRow(string groupKey, string groupName, bool isCollapsed, int count)
            : base(groupName)
        {
            GroupKey = groupKey;
            Count = count;
            CountText = $"({count})";
            _isExpanded = !isCollapsed;
        }

        public void SetExpanded(bool expanded)
        {
            IsExpanded = expanded;
        }

        private bool _isExpanded;
    }
}
