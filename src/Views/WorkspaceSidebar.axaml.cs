using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace SourceFork.Views
{
    public partial class WorkspaceSidebar : UserControl
    {
        private PointerPressedEventArgs _dragStart;
        private bool _dragStarted;
        private string _dragSourceId;
        private string _dropTargetId;
        private bool _dropAfterTarget;
        private bool _canDrop;
        private readonly DataFormat<string> _dragData = DataFormat.CreateStringApplicationFormat("sourcefork-sidebar-repo");
        private readonly DispatcherTimer _dragScrollTimer;
        private ViewModels.Launcher _launcher;
        private ScrollViewer _dragScrollViewer;
        private double _dragScrollDirection;

        public WorkspaceSidebar()
        {
            InitializeComponent();
            PagesList.AddHandler(PointerPressedEvent, OnPagesPointerPressed, RoutingStrategies.Tunnel, true);
            DataContextChanged += OnDataContextChanged;

            _dragScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
            _dragScrollTimer.Tick += OnDragScrollTick;
        }

        private void OnDataContextChanged(object sender, EventArgs e)
        {
            AttachLauncher(DataContext as ViewModels.Launcher);
            Dispatcher.UIThread.Post(ScrollToActiveRow, DispatcherPriority.Loaded);
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);

            // The Launcher is constructed before the view gets its DataContext, so the
            // first ActiveRowChanged event is fired without any subscriber. Scroll once
            // the list has containers to make the active repository visible on startup.
            AttachLauncher(DataContext as ViewModels.Launcher);
            Dispatcher.UIThread.Post(ScrollToActiveRow, DispatcherPriority.Loaded);
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            AttachLauncher(null);
            base.OnDetachedFromVisualTree(e);
        }

        private void AttachLauncher(ViewModels.Launcher launcher)
        {
            if (ReferenceEquals(_launcher, launcher))
                return;

            if (_launcher != null)
                _launcher.ActiveRowChanged -= OnActiveRowChanged;

            _launcher = launcher;

            if (_launcher != null)
                _launcher.ActiveRowChanged += OnActiveRowChanged;
        }

        private void ScrollToActiveRow()
        {
            if (_launcher == null)
                return;

            var row = _launcher.VisiblePages.FirstOrDefault(x => x.Page == _launcher.ActivePage);
            if (row != null && PagesList.ItemCount > 0)
                PagesList.ScrollIntoView(row);
        }

        private void OnActiveRowChanged(ViewModels.RepositoryListRow row)
        {
            if (row == null || _launcher == null || !_launcher.VisiblePages.Contains(row))
                return;

            Dispatcher.UIThread.Post(() =>
            {
                if (_launcher != null && _launcher.VisiblePages.Contains(row))
                    PagesList.ScrollIntoView(row);
            }, DispatcherPriority.Background);
        }

        private void OnClearSidebarFilter(object sender, RoutedEventArgs e)
        {
            if (DataContext is ViewModels.Launcher launcher)
                launcher.RepositoryFilter = string.Empty;

            SidebarSearchBox.Focus();
            e.Handled = true;
        }

        private void OnSidebarSearchKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape || DataContext is not ViewModels.Launcher launcher)
                return;

            launcher.RepositoryFilter = string.Empty;
            e.Handled = true;
        }

        private MenuItem BuildMoveToGroupMenu(ViewModels.RepositoryNode node)
        {
            var menu = new MenuItem()
            {
                Header = App.Text("Sidebar.MoveToGroup"),
                Icon = this.CreateMenuIcon("Icons.Tags"),
            };

            var current = node.PrimaryTag ?? string.Empty;
            var prefs = ViewModels.Preferences.Instance;
            var keys = prefs.RepositoryNodes
                .Select(x => x.PrimaryTag ?? string.Empty)
                .Where(x => !string.IsNullOrEmpty(x) && !prefs.IsRepositoryGroupHidden(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Keep "No Tag" available as the last destination.
            keys.Add(string.Empty);

            foreach (var key in keys)
            {
                if (string.Equals(key, current, StringComparison.OrdinalIgnoreCase))
                    continue;

                var item = new MenuItem()
                {
                    Header = string.IsNullOrEmpty(key) ? App.Text("RepositoryTags.NoPrimary") : $"#{key}",
                };

                item.Click += (_, ev) =>
                {
                    var tags = node.Tags?.ToList() ?? [];
                    if (!string.IsNullOrEmpty(key) && !tags.Any(t => t.Equals(key, StringComparison.OrdinalIgnoreCase)))
                        tags.Add(key);

                    node.SetTags(tags, key);
                    ViewModels.RepositoryListSorter.NotifyChanged();
                    ev.Handled = true;
                };
                menu.Items.Add(item);
            }

            return menu;
        }

        private async Task RelocateRepositoryAsync(ViewModels.RepositoryNode node)
        {
            var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storage == null)
                return;

            var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions()
            {
                Title = App.Text("Sidebar.RelocateRepository"),
                AllowMultiple = false,
            });

            if (folders.Count == 0)
                return;

            var path = folders[0].Path.LocalPath;
            var isBare = await new Commands.IsBareRepository(path).GetResultAsync();
            if (!isBare)
            {
                var root = await new Commands.QueryRepositoryRootPath(path).GetResultAsync();
                if (!root.IsSuccess || string.IsNullOrWhiteSpace(root.StdOut))
                {
                    Models.Notification.Send(null, App.Text("Sidebar.RelocateInvalid"), true);
                    return;
                }

                path = root.StdOut.Trim();
            }

            if (!ViewModels.Preferences.Instance.RelocateNode(node, path))
            {
                Models.Notification.Send(null, App.Text("Sidebar.RelocateDuplicate"), true);
                return;
            }

            ViewModels.RepositoryListSorter.NotifyChanged();
            await node.UpdateStatusAsync(true, null);
            ViewModels.RepositoryListSorter.NotifyChanged();
        }

        private void OnTagFilterMenu(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || DataContext is not ViewModels.Launcher launcher)
                return;

            var menu = new ContextMenu()
            {
                Placement = PlacementMode.BottomEdgeAlignedLeft,
                VerticalOffset = -6,
            };

            var header = new MenuItem()
            {
                Header = App.Text("Sidebar.FilterByTags"),
                IsEnabled = false,
            };
            menu.Items.Add(header);

            var tags = launcher.GetAvailableTags();
            if (tags.Count == 0)
            {
                menu.Items.Add(new MenuItem()
                {
                    Header = App.Text("Sidebar.NoTags"),
                    IsEnabled = false,
                });
            }
            else
            {
                foreach (var tag in tags)
                {
                    var item = new MenuItem();
                    item.Header = $"#{tag}  ({launcher.GetTagRepositoryCount(tag)})";
                    if (launcher.IsTagFiltered(tag))
                        item.Icon = this.CreateMenuIcon("Icons.Check");
                    item.Click += (_, ev) =>
                    {
                        launcher.ToggleTagFilter(tag);
                        ev.Handled = true;
                    };
                    menu.Items.Add(item);
                }
            }

            if (launcher.HasTagFilters)
            {
                menu.Items.Add(new MenuItem() { Header = "-" });

                var clear = new MenuItem();
                clear.Header = App.Text("Tags.ClearFilter");
                clear.Icon = this.CreateMenuIcon("Icons.Clear");
                clear.Click += (_, ev) =>
                {
                    launcher.ClearTagFilters();
                    ev.Handled = true;
                };
                menu.Items.Add(clear);
            }

            // Keep tag-group management reachable even when every group is hidden.
            menu.Items.Add(new MenuItem() { Header = "-" });

            var refreshAll = new MenuItem();
            refreshAll.Header = App.Text("Sidebar.RefreshAll");
            refreshAll.Icon = this.CreateMenuIcon("Icons.Loading");
            refreshAll.Click += async (_, ev) =>
            {
                await launcher.RefreshAllStatusesAsync();
                ev.Handled = true;
            };
            menu.Items.Add(refreshAll);

            var manage = new MenuItem();
            manage.Header = App.Text("RepositorySort.ManageGroups");
            manage.Icon = this.CreateMenuIcon("Icons.Tags");
            manage.Click += async (_, ev) =>
            {
                await this.ShowDialogAsync(new ViewModels.ManageRepositoryGroups());
                ev.Handled = true;
            };
            menu.Items.Add(manage);

            menu.Open(button);
            e.Handled = true;
        }

        private async Task CloseRowAsync(ViewModels.RepositoryListRow row)
        {
            if (row.Node is not { IsRepository: true } node ||
                DataContext is not ViewModels.Launcher launcher)
                return;

            if (node.HasTags && TopLevel.GetTopLevel(this) is Window owner)
            {
                var confirm = new Confirm();
                confirm.SetData(App.Text("RepositoryHistory.ExcludeTaggedConfirm", node.Name), Models.ConfirmButtonType.OkCancel);
                if (!await confirm.ShowDialog<bool>(owner))
                    return;
            }

            var index = launcher.VisiblePages.IndexOf(row);
            launcher.RemoveRepositoryFromList(node, index);
        }

        private void OnPagesPointerPressed(object sender, PointerPressedEventArgs e)
        {
            var item = FindListBoxItem(e.Source);
            if (item?.DataContext is not ViewModels.RepositoryListRow row)
                return;

            var properties = e.GetCurrentPoint(PagesList).Properties;
            if (properties.IsRightButtonPressed)
            {
                // Right click opens the row menu without changing the current selection.
                e.Handled = true;
                return;
            }

            if (!properties.IsLeftButtonPressed)
                return;

            if (FindCloseButton(e.Source) != null)
            {
                // Handle the close button before the list item can select or open the row.
                e.Handled = true;
                _ = CloseRowAsync(row);
                return;
            }

            if (row is ViewModels.RepositoryGroupRow group)
            {
                e.Handled = true;
                Dispatcher.UIThread.Post(() => ToggleGroup(group), DispatcherPriority.Background);
            }
        }

        private void OnRowPointerPressed(object sender, PointerPressedEventArgs e)
        {
            ResetDrag();

            if (sender is not Grid { DataContext: ViewModels.RepositoryListRow { Node.IsRepository: true } })
                return;

            if (!e.GetCurrentPoint(sender as Visual).Properties.IsLeftButtonPressed)
                return;

            _dragStart = e;
        }

        private void OnRowPointerReleased(object sender, PointerReleasedEventArgs e)
        {
            ResetDrag();
        }

        private void OnRowPointerCaptureLost(object sender, PointerCaptureLostEventArgs e)
        {
            ResetDrag();
        }

        private async void OnRowPointerMoved(object sender, PointerEventArgs e)
        {
            if (_dragStart == null || _dragStarted)
                return;

            if (sender is not Grid { DataContext: ViewModels.RepositoryListRow { Node.IsRepository: true } row } grid)
            {
                _dragStart = null;
                return;
            }

            if (TopLevel.GetTopLevel(grid) == null ||
                _dragStart.Source is not Visual pressSource ||
                TopLevel.GetTopLevel(pressSource) == null)
            {
                _dragStart = null;
                return;
            }

            if (!e.GetCurrentPoint(grid).Properties.IsLeftButtonPressed)
            {
                _dragStart = null;
                return;
            }

            var delta = e.GetPosition(grid) - _dragStart.GetPosition(grid);
            if (delta.X * delta.X + delta.Y * delta.Y < 64)
                return;

            _dragStarted = true;
            _dragSourceId = row.Node.Id;

            try
            {
                var data = new DataTransfer();
                data.Add(DataTransferItem.Create(_dragData, row.Node.Id));
                await DragDrop.DoDragDropAsync(_dragStart, data, DragDropEffects.Move);
            }
            catch (Exception ex)
            {
                // The source row can be rebuilt while the pointer is still pressed.
                // Do not let a stale drag event crash the application.
                Console.Error.WriteLine($"Sidebar drag start failed: {ex}");
            }
            finally
            {
                ResetDrag();
            }
        }

        private void OnPagesDragOver(object sender, DragEventArgs e)
        {
            if (!e.DataTransfer.Contains(_dragData) || !UpdateDropIndicator(e))
            {
                HideDropIndicator();
                StopDragAutoScroll();
                e.DragEffects = DragDropEffects.None;
                e.Handled = true;
                return;
            }

            UpdateDragAutoScroll(e);
            e.DragEffects = DragDropEffects.Move;
            e.Handled = true;
        }

        private void OnPagesDragLeave(object sender, DragEventArgs e)
        {
            HideDropIndicator();
            StopDragAutoScroll();
            e.Handled = true;
        }

        private void UpdateDragAutoScroll(DragEventArgs e)
        {
            _dragScrollViewer ??= PagesList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            var viewer = _dragScrollViewer;
            if (viewer == null)
            {
                StopDragAutoScroll();
                return;
            }

            const double EdgeSize = 28;
            var position = e.GetPosition(viewer);
            if (position.Y < EdgeSize)
                _dragScrollDirection = -1;
            else if (position.Y > viewer.Bounds.Height - EdgeSize)
                _dragScrollDirection = 1;
            else
                _dragScrollDirection = 0;

            if (_dragScrollDirection == 0)
                StopDragAutoScroll();
            else if (!_dragScrollTimer.IsEnabled)
                _dragScrollTimer.Start();
        }

        private void OnDragScrollTick(object sender, EventArgs e)
        {
            var viewer = _dragScrollViewer;
            if (viewer == null || _dragScrollDirection == 0)
            {
                StopDragAutoScroll();
                return;
            }

            var maximum = Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height);
            var y = Math.Clamp(viewer.Offset.Y + _dragScrollDirection * 24, 0, maximum);
            viewer.Offset = new Vector(viewer.Offset.X, y);
        }

        private void StopDragAutoScroll()
        {
            _dragScrollDirection = 0;
            _dragScrollTimer.Stop();
        }

        private void OnPagesDrop(object sender, DragEventArgs e)
        {
            if (e.DataTransfer.TryGetValue(_dragData) is not { Length: > 0 } sourceId || !_canDrop)
            {
                ResetDrag();
                return;
            }

            var prefs = ViewModels.Preferences.Instance;
            var targetId = _dropTargetId;
            var afterTarget = _dropAfterTarget;

            if (string.IsNullOrEmpty(targetId))
                prefs.MoveRepositoryNodeToEnd(sourceId);
            else if (afterTarget)
                prefs.MoveRepositoryNodeAfter(sourceId, targetId);
            else
                prefs.MoveRepositoryNodeBefore(sourceId, targetId);

            prefs.SetRepositoryGroupItemSort(prefs.FindNode(sourceId)?.PrimaryTag, Models.RepositorySortMode.Custom);
            ViewModels.RepositoryListSorter.NotifyChanged();

            ResetDrag();
            e.Handled = true;
        }

        private bool UpdateDropIndicator(DragEventArgs e)
        {
            if (DataContext is not ViewModels.Launcher launcher)
                return false;

            var prefs = ViewModels.Preferences.Instance;
            var item = FindListBoxItem(e.Source);
            var pointer = e.GetPosition(DropIndicatorLayer);
            var source = string.IsNullOrEmpty(_dragSourceId) ? null : prefs.FindNode(_dragSourceId);

            if (item?.DataContext is ViewModels.RepositoryGroupRow group)
            {
                if (!IsSameGroup(source, group.GroupKey))
                {
                    HideDropIndicator();
                    return false;
                }

                var top = item.TranslatePoint(new Point(0, 0), DropIndicatorLayer)?.Y;
                var target = FindFirstRepositoryInGroup(launcher.VisiblePages, group);
                if (top == null || target == null)
                {
                    HideDropIndicator();
                    return false;
                }

                ShowDropIndicator(top.Value + item.Bounds.Height, target, false);
                return true;
            }

            if (item?.DataContext is ViewModels.RepositoryListRow row && row.Node is { IsRepository: true } node)
            {
                if (!IsSameGroup(source, node))
                {
                    HideDropIndicator();
                    return false;
                }

                var top = item.TranslatePoint(new Point(0, 0), DropIndicatorLayer)?.Y;
                if (top == null)
                {
                    HideDropIndicator();
                    return false;
                }

                var after = pointer.Y > top.Value + item.Bounds.Height / 2;
                ShowDropIndicator(after ? top.Value + item.Bounds.Height : top.Value, node.Id, after);
                return true;
            }

            var last = launcher.VisiblePages.LastOrDefault(x => x.Node is { IsRepository: true });
            if (last?.Node == null || !IsSameGroup(source, last.Node))
            {
                HideDropIndicator();
                return false;
            }

            ShowDropIndicator(DropIndicatorLayer.Bounds.Height, null, false);
            return true;
        }

        private static string FindFirstRepositoryInGroup(System.Collections.Generic.IList<ViewModels.RepositoryListRow> rows, ViewModels.RepositoryGroupRow group)
        {
            var index = rows.IndexOf(group);
            for (var i = index + 1; i < rows.Count; i++)
            {
                if (rows[i] is ViewModels.RepositoryGroupRow)
                    break;

                if (rows[i].Node is { IsRepository: true } node)
                    return node.Id;
            }

            return null;
        }

        private static bool IsSameGroup(ViewModels.RepositoryNode source, string groupKey)
        {
            if (source == null)
                return true;

            return string.Equals(source.PrimaryTag ?? string.Empty, groupKey ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSameGroup(ViewModels.RepositoryNode source, ViewModels.RepositoryNode target)
        {
            if (source == null || target == null)
                return true;

            return string.Equals(source.PrimaryTag ?? string.Empty, target.PrimaryTag ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        private void ShowDropIndicator(double y, string targetId, bool afterTarget)
        {
            var height = DropIndicatorLayer.Bounds.Height;
            var top = Math.Clamp(y - 1, 0, Math.Max(0, height - 2));

            DropIndicator.Width = DropIndicatorLayer.Bounds.Width;
            Canvas.SetLeft(DropIndicator, 0);
            Canvas.SetTop(DropIndicator, top);
            DropIndicator.IsVisible = true;

            _dropTargetId = targetId;
            _dropAfterTarget = afterTarget;
            _canDrop = true;
        }

        private void HideDropIndicator()
        {
            DropIndicator.IsVisible = false;
            _dropTargetId = null;
            _dropAfterTarget = false;
            _canDrop = false;
        }

        private void ResetDrag()
        {
            _dragStart = null;
            _dragStarted = false;
            _dragSourceId = null;
            StopDragAutoScroll();
            HideDropIndicator();
        }

        private void ToggleGroup(ViewModels.RepositoryGroupRow group)
        {
            PagesList.ToggleGroupPreservingScroll(() =>
            {
                ViewModels.Preferences.Instance.ToggleRepositoryGroupCollapsed(group.GroupKey);
                ViewModels.RepositoryListSorter.NotifyChanged();
            });

            // Rows that just became visible may not have been polled while collapsed.
            if (DataContext is ViewModels.Launcher launcher)
                _ = launcher.RefreshRepositoryStatusesAsync(false);
        }

        private static Button FindCloseButton(object source)
        {
            if (source is Button self && self.Classes.Contains("page_close"))
                return self;

            var button = (source as Visual)?.FindAncestorOfType<Button>();
            return button != null && button.Classes.Contains("page_close") ? button : null;
        }

        private static ListBoxItem FindListBoxItem(object source)
        {
            if (source is ListBoxItem item)
                return item;

            return (source as Visual)?.FindAncestorOfType<ListBoxItem>();
        }

        private void OnPagesContextRequested(object sender, ContextRequestedEventArgs e)
        {
            var item = FindListBoxItem(e.Source);
            if (item?.DataContext is not ViewModels.RepositoryListRow row)
                return;

            if (row is ViewModels.RepositoryGroupRow group)
            {
                var groupMenu = RepositoryGroupContextMenu.Build(
                    this,
                    group,
                    () => ToggleGroup(group));
                groupMenu.Open(item);
                e.Handled = true;
                return;
            }

            if (row.Node is not { } node || DataContext is not ViewModels.Launcher launcher)
                return;

            var menu = new ContextMenu();
            var page = row.Page;

            if (node.IsRepository)
            {
                if (page?.Data is ViewModels.Repository repo)
                {
                    var refresh = new MenuItem();
                    refresh.Header = App.Text("PageTabBar.Tab.Refresh");
                    refresh.Icon = this.CreateMenuIcon("Icons.Loading");
                    refresh.Click += (_, ev) =>
                    {
                        repo.RefreshAll();
                        ev.Handled = true;
                    };
                    menu.Items.Add(refresh);
                }
                else
                {
                    var open = new MenuItem();
                    open.Header = App.Text("Open");
                    open.Icon = this.CreateMenuIcon("Icons.Repositories");
                    open.Click += (_, ev) =>
                    {
                        node.Open();
                        ev.Handled = true;
                    };
                    menu.Items.Add(open);

                    var refreshStatus = new MenuItem();
                    refreshStatus.Header = App.Text("Sidebar.RefreshStatus");
                    refreshStatus.Icon = this.CreateMenuIcon("Icons.Loading");
                    refreshStatus.Click += async (_, ev) =>
                    {
                        await node.UpdateStatusAsync(true, null);
                        launcher.RefreshRepositoryFilters();
                        ev.Handled = true;
                    };
                    menu.Items.Add(refreshStatus);
                }

                if (node.IsInvalid)
                {
                    var relocate = new MenuItem();
                    relocate.Header = App.Text("Sidebar.RelocateRepository");
                    relocate.Icon = this.CreateMenuIcon("Icons.Folder.Open");
                    relocate.Click += async (_, ev) =>
                    {
                        await RelocateRepositoryAsync(node);
                        ev.Handled = true;
                    };
                    menu.Items.Add(relocate);
                }

                if (page != null)
                {
                    var close = new MenuItem();
                    close.Header = App.Text("PageTabBar.Tab.Close");
                    close.Icon = this.CreateMenuIcon("Icons.Close");
                    close.Click += (_, ev) =>
                    {
                        launcher.CloseTab(page);
                        ev.Handled = true;
                    };
                    menu.Items.Add(close);
                }

                menu.Items.Add(new MenuItem() { Header = "-" });

                var explore = new MenuItem();
                explore.Header = App.Text("Repository.Explore");
                explore.Icon = this.CreateMenuIcon("Icons.Explore");
                explore.Click += (_, ev) =>
                {
                    var target = Directory.Exists(node.Id) ? node.Id : Path.GetDirectoryName(node.Id);
                    if (!string.IsNullOrEmpty(target))
                        Native.OS.OpenInFileManager(target);

                    ev.Handled = true;
                };
                menu.Items.Add(explore);

                var terminal = new MenuItem();
                terminal.Header = App.Text("Repository.Terminal");
                terminal.Icon = this.CreateMenuIcon("Icons.Terminal");
                terminal.IsEnabled = Directory.Exists(node.Id);
                terminal.Click += (_, ev) =>
                {
                    node.OpenTerminal();
                    ev.Handled = true;
                };
                menu.Items.Add(terminal);

                var copyPath = new MenuItem();
                copyPath.Header = App.Text("PageTabBar.Tab.CopyPath");
                copyPath.Icon = this.CreateMenuIcon("Icons.Copy");
                copyPath.Click += async (_, ev) =>
                {
                    await this.CopyTextAsync(node.Id);
                    ev.Handled = true;
                };
                menu.Items.Add(copyPath);

                var tags = new MenuItem();
                tags.Header = App.Text("RepositoryTags.Edit");
                tags.Icon = this.CreateMenuIcon("Icons.Tags");
                tags.Click += async (_, ev) =>
                {
                    await this.ShowDialogAsync(node.CreateTagEditor());
                    ev.Handled = true;
                };
                menu.Items.Add(tags);

                var moveToGroup = BuildMoveToGroupMenu(node);
                if (moveToGroup.Items.Count > 0)
                    menu.Items.Add(moveToGroup);

                menu.Items.Add(new MenuItem() { Header = "-" });

                var hide = new MenuItem();
                hide.Header = App.Text("Sidebar.HideRepository");
                hide.Icon = this.CreateMenuIcon("Icons.EyeClose");
                hide.Click += (_, ev) =>
                {
                    // Keep the node recoverable through the hidden-repository list
                    // instead of losing its tags/order immediately.
                    launcher.RemoveRepositoryFromList(node, hide: true);
                    ev.Handled = true;
                };
                menu.Items.Add(hide);

                var remove = new MenuItem();
                remove.Header = App.Text("Repository.RemoveFromList");
                remove.Icon = this.CreateMenuIcon("Icons.Minus");
                remove.Click += (_, ev) =>
                {
                    node.Delete();
                    ev.Handled = true;
                };
                menu.Items.Add(remove);
            }

            menu.Open(item);
            e.Handled = true;
        }
    }
}
