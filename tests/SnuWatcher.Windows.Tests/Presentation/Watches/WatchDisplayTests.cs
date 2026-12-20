using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Markup;
using System.Windows.Threading;
using System.Xml.Linq;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Core;
using SnuWatcher.Desktop.Presentation;
using SnuWatcher.Windows.Presentation.Watches;
using Xunit;

namespace SnuWatcher.Windows.Tests.Presentation.Watches;

public sealed class WatchDisplayTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TabHeaderUsesThePaletteForBothHeaderShapes(bool highContrast) => OnStaAsync(() =>
    {
        var root = new StackPanel();
        AddTheme(root.Resources, highContrast);
        var plain = new TextBlock { Text = "Section details" };
        var nested = new TextBlock { Text = "Watch selected sections" };
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(nested);
        var badge = new TextBlock { Text = "1" };
        badge.SetResourceReference(TextBlock.ForegroundProperty, "Snu.OnBlue");
        header.Children.Add(badge);

        var tabs = new TabControl { Style = (Style)root.Resources["Student.Tabs"] };
        tabs.Items.Add(new TabItem { Header = plain });
        tabs.Items.Add(new TabItem { Header = header });
        root.Children.Add(tabs);
        var headerStyle = root.Resources["Student.TabLabel"] as Style;
        if (headerStyle is not null)
        {
            plain.Style = headerStyle;
            nested.Style = headerStyle;
        }

        var selected = (Brush)root.Resources["Snu.NavSelectedText"];
        var idle = (Brush)root.Resources["Snu.InkSecondary"];
        for (var index = 0; index < 2; index++)
        {
            tabs.SelectedIndex = index;
            root.Measure(new(600, 140));
            root.Arrange(new(0, 0, 600, 140));
            root.UpdateLayout();
            var tab = (TabItem)tabs.Items[index];
            var presenter = Assert.IsType<ContentPresenter>(tab.Template.FindName("HeaderText", tab));
            Assert.Same(selected, TextElement.GetForeground(presenter));
            Assert.Same(selected, index == 0 ? plain.Foreground : nested.Foreground);
            Assert.Same(idle, index == 0 ? nested.Foreground : plain.Foreground);
            Assert.Same(root.Resources["Snu.OnBlue"], badge.Foreground);
        }
    });

    [Theory]
    [InlineData(false, "Ui.WatchRemoved")]
    [InlineData(true, "Ui.WatchRemovedReloadFailed")]
    public async Task RemovalMessageFollowsTheConfirmedReceipt(bool failReload, string expectedKey)
    {
        await using var fixture = new WatchPresentationFixture();
        var watch = fixture.Add(1);
        await fixture.ViewModel.ReloadCommand.ExecuteAsync();
        await fixture.ViewModel.SelectWatchAsync(watch.Subscription.Id);
        fixture.Change = (change, _) =>
        {
            var receipt = fixture.Apply(change);
            fixture.FailReads = failReload;
            return Task.FromResult(receipt);
        };

        await fixture.ViewModel.RemoveCommand.ExecuteAsync();

        Assert.IsType<RemoveSubscription>(Assert.Single(fixture.Changes));
        Assert.Null(fixture.Find(watch.Subscription.Id));
        Assert.Null(fixture.ViewModel.State.SelectedId);
        Assert.Equal(expectedKey, fixture.ViewModel.State.MessageKey);
    }

    [Fact]
    public async Task SingleSectionSelectionFollowsStableIdAcrossHealthRefresh()
    {
        await using var fixture = new WatchPresentationFixture();
        fixture.Add(1);
        var key = WatchPresentationFixture.Key("002");
        var watch = fixture.Add(2, sections: [fixture.Current(key)]);
        await fixture.ViewModel.ReloadCommand.ExecuteAsync();
        var original = fixture.ViewModel.State.Rows.Single(row => row.Id == watch.Subscription.Id);
        var detailsOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(fixture.ViewModel.State)
                && fixture.ViewModel.State is { SelectionPending: false, Details: not null })
                detailsOpened.TrySetResult();
        };
        await fixture.Dispatcher.InvokeAsync(() => fixture.ViewModel.SelectedRow = original);
        await detailsOpened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(watch.Subscription.Id, fixture.ViewModel.State.SelectedId);
        var detailsReadCount = fixture.DetailReads;
        fixture.Put(new(watch.Stamp, watch.Subscription, [fixture.Current(key, enrolled: 40)]));

        await fixture.ViewModel.ReloadCommand.ExecuteAsync();

        Assert.True(fixture.DetailReads > detailsReadCount);
        var refreshed = fixture.ViewModel.State.Rows.Single(row => row.Id == watch.Subscription.Id);
        Assert.NotEqual(original.Health, refreshed.Health);
        Assert.Same(refreshed, fixture.ViewModel.SelectedRow);
        Assert.Equal("40/40", Assert.Single(fixture.ViewModel.State.Details!.Members).CountsText);
    }

    [Theory]
    [InlineData(0, "Less than a minute", "1분 미만")]
    [InlineData(59, "Less than a minute", "1분 미만")]
    [InlineData(60, "1 minute", "1분")]
    [InlineData(180, "3 minutes", "3분")]
    [InlineData(3599, "59 minutes", "59분")]
    [InlineData(3600, "1 hour", "1시간")]
    [InlineData(7200, "2 hours", "2시간")]
    [InlineData(86399, "23 hours", "23시간")]
    [InlineData(86400, "1 day", "1일")]
    [InlineData(9515605, "110 days", "110일")]
    [InlineData(-1, "—", "—")]
    [InlineData(null, "—", "—")]
    public async Task ObservationAgeUsesLocalizedUnitsAndFollowsLanguageChanges(int? seconds, string english, string korean)
    {
        await using var fixture = new WatchPresentationFixture();
        var key = WatchPresentationFixture.Key();
        var section = seconds is { } elapsed ? fixture.Current(key, age: TimeSpan.FromSeconds(elapsed)) : SectionSnapshot.Unchecked(key);
        var watch = fixture.Add(1, sections: [section]);
        await fixture.ViewModel.SelectWatchAsync(watch.Subscription.Id);
        var data = new { SelectedMember = Assert.Single(fixture.ViewModel.State.Details!.Members) };

        await OnStaAsync(() =>
        {
            var source = ReadWatchView();
            var age = new XElement(source.Descendants(Presentation + "TextBlock").Single(element =>
                (string?)element.Attribute("Grid.Row") == "3" && (string?)element.Attribute("Grid.Column") == "1"));
            age.SetAttributeValue("Style", null);
            XNamespace present = "clr-namespace:SnuWatcher.Desktop.Presentation";
            if (age.Attribute(present + "CountText.Message") is { } message)
            {
                age.SetAttributeValue(XNamespace.Get(present.NamespaceName + ";assembly=SnuWatcher.Windows.Tests") + "CountText.Message", message.Value);
                message.Remove();
            }
            var text = (TextBlock)XamlReader.Parse(age.ToString());
            text.Resources.MergedDictionaries.Add(Dictionary("Strings.en"));
            text.DataContext = data;
            text.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            Assert.Equal(english, text.Text);
            text.Resources.MergedDictionaries[0] = Dictionary("Strings.ko");
            text.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            Assert.Equal(korean, text.Text);
        });
    }

    [Theory]
    [InlineData("CheckBox", "{StaticResource {x:Type CheckBox}}")]
    [InlineData("DatePicker", "{StaticResource Student.DateField}")]
    public void WatchExpiryControlKeepsItsThemeStyle(string type, string basedOn)
    {
        var style = Assert.Single(ReadWatchView().Descendants(Presentation + (type + ".Style")));
        Assert.Equal(basedOn, (string?)style.Element(Presentation + "Style")?.Attribute("BasedOn"));
    }

    [Fact]
    public void ActualTabLabelsUseTheHeaderForegroundStyle()
    {
        var view = ReadView("FindCoursesView");
        var tabs = view.Descendants(Presentation + "TabControl")
            .Where(tab => (string?)tab.Attribute("Style") == "{DynamicResource Student.Tabs}");
        Assert.Equal(2, tabs.Count());
        var headers = tabs.SelectMany(tab => tab.Descendants(Presentation + "TabItem.Header")).ToArray();
        Assert.Equal(4, headers.Length);
        foreach (var header in headers)
        {
            var label = Assert.Single(header.Descendants(Presentation + "TextBlock"),
                text => (string?)text.Attribute("Foreground") != "{DynamicResource Snu.OnBlue}");
            var key = (string?)label.Attribute("Text");
            Assert.True((string?)label.Attribute("Style") == "{StaticResource Student.TabLabel}",
                $"Find courses header {key} must use Student.TabLabel.");
        }
    }

    [Theory]
    [InlineData(false, "Ui.WatchRemoved")]
    [InlineData(true, "Ui.WatchRemovedReloadFailed")]
    public Task CompactDetailsDisplaysConfirmedRemoval(bool failReload, string expectedKey) => OnStaWithDispatcherAsync(async () =>
    {
        await using var fixture = new WatchPresentationFixture();
        var watch = fixture.Add(1);
        var model = fixture.ViewModel;
        await model.ReloadCommand.ExecuteAsync();
        await model.SelectWatchAsync(watch.Subscription.Id);
        fixture.Change = (change, _) =>
        {
            var receipt = fixture.Apply(change);
            fixture.FailReads = failReload;
            return Task.FromResult(receipt);
        };
        var view = ReadView("MyWatchesView");
        var details = view.Descendants(Presentation + "Border").Single(element => (string?)element.Attribute(Xaml + "Name") == "DetailsPanel");
        var status = details.Descendants(Presentation + "TextBlock")
            .Where(element => (string?)element.Attribute(Xaml + "Name") == "CompactRemovalMessage")
            .Select(element => new XElement(element)).ToArray();
        foreach (var element in status)
        {
            var key = element.Attribute(XNamespace.Get("clr-namespace:SnuWatcher.Desktop.Presentation") + "ResourceText.Key")!;
            element.SetAttributeValue(XNamespace.Get("clr-namespace:SnuWatcher.Desktop.Presentation;assembly=SnuWatcher.Windows.Tests")
                + "ResourceText.Key", key.Value);
            key.Remove();
        }
        var panel = (StackPanel)XamlReader.Parse(new XElement(Presentation + "StackPanel",
            new XAttribute(XNamespace.Xmlns + "x", Xaml),
            new XElement(Presentation + "StackPanel", new XAttribute(Xaml + "Name", "CompactNavigation")), status).ToString());
        panel.Resources.MergedDictionaries.Add(Dictionary("Strings.en"));
        panel.DataContext = model;
        var navigation = (StackPanel)panel.FindName("CompactNavigation");
        await panel.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        Assert.DoesNotContain(panel.Children.OfType<TextBlock>(), text => text.Visibility == Visibility.Visible);

        await model.RemoveCommand.ExecuteAsync();
        panel.Measure(new(640, 352));
        panel.Arrange(new(0, 0, 640, 352));
        await panel.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        panel.UpdateLayout();

        var message = Assert.Single(panel.Children.OfType<TextBlock>());
        Assert.Equal(Visibility.Visible, message.Visibility);
        Assert.True(message.ActualHeight > 0);
        Assert.Equal((string)panel.FindResource(expectedKey), message.Text);
        panel.Resources.MergedDictionaries[0] = Dictionary("Strings.ko");
        Assert.Equal((string)panel.FindResource(expectedKey), message.Text);
        navigation.Visibility = Visibility.Collapsed;
        Assert.Equal(Visibility.Collapsed, message.Visibility);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task GroupedGridKeepsSelectionAcrossHealthRefresh(bool group) => OnStaWithDispatcherAsync(async () =>
    {
        await using var fixture = new WatchPresentationFixture();
        await using var model = new WatchListViewModel(fixture, fixture, fixture,
            new WpfUiDispatcher(Dispatcher.CurrentDispatcher), fixture.Clock, () => fixture.AppliedTarget, _ => "2학기");
        fixture.Add(1);
        var key = WatchPresentationFixture.Key("002");
        var other = fixture.Current(WatchPresentationFixture.Key("003"));
        var watch = fixture.Add(2, sections: group ? [fixture.Current(key), other] : [fixture.Current(key)]);

        var view = ReadView("MyWatchesView");
        var data = view.Descendants(Presentation + "CollectionViewSource").Single();
        var selector = view.Descendants(Presentation + "DataGrid").Single(element => (string?)element.Attribute(Xaml + "Name") == "WatchRows");
        var gridMarkup = new XElement(Presentation + "DataGrid", selector.Attributes().Where(attribute =>
            attribute.Name == Xaml + "Name" || attribute.Name.LocalName is "ItemsSource" or "SelectedItem" or "IsSynchronizedWithCurrentItem"));
        var host = (Grid)XamlReader.Parse(new XElement(Presentation + "Grid", new XAttribute(XNamespace.Xmlns + "x", Xaml),
            new XElement(Presentation + "Grid.Resources", new XElement(data)), gridMarkup).ToString());
        host.DataContext = model;
        var grid = (DataGrid)host.FindName("WatchRows");
        await model.ReloadCommand.ExecuteAsync();
        host.Measure(new(480, 350));
        host.Arrange(new(0, 0, 480, 350));
        await host.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        var original = model.State.Rows.Single(row => row.Id == watch.Subscription.Id);
        Assert.Contains(original, grid.Items.Cast<object>());
        Assert.NotEmpty(grid.Items.Groups!);

        var detailsOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(model.State) && model.State is { SelectionPending: false, Details: not null })
                detailsOpened.TrySetResult();
        };
        grid.SetCurrentValue(DataGrid.SelectedItemProperty, original);
        await detailsOpened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var updated = fixture.Current(key, enrolled: 40);
        fixture.Put(new(watch.Stamp, watch.Subscription, group ? [updated, other] : [updated]));

        await model.ReloadCommand.ExecuteAsync();
        await host.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        host.UpdateLayout();

        var refreshed = model.State.Rows.Single(row => row.Id == watch.Subscription.Id);
        Assert.NotSame(original, refreshed);
        if (group) Assert.Equal(original, refreshed);
        else Assert.NotEqual(original.Health, refreshed.Health);
        Assert.Equal("40/40", model.State.Details!.Members.First(member => member.Key == key).CountsText);
        Assert.Equal(refreshed, Assert.IsType<WatchRow>(grid.SelectedItem));
    });

    private static Task OnStaWithDispatcherAsync(Func<Task> action) => OnStaAsync(() =>
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        var task = dispatcher.InvokeAsync(action).Task.Unwrap();
        _ = task.ContinueWith(_ => dispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    });

    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static XDocument ReadWatchView() => ReadView("MyWatchesView");
    private static XDocument ReadView(string name) => XDocument.Load(Path.Combine(AppContext.BaseDirectory, name + ".xaml"));

    private static void AddTheme(ResourceDictionary resources, bool highContrast)
    {
        resources.MergedDictionaries.Add(Dictionary(highContrast ? "StudentPalette.HighContrast" : "StudentPalette"));
        resources.MergedDictionaries.Add(Dictionary("StudentTheme"));
    }

    private static ResourceDictionary Dictionary(string name) => new()
    {
        Source = new($"/SnuWatcher.Windows.Tests;component/Resources/{name}.xaml", UriKind.Relative)
    };

    private static Task OnStaAsync(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                completion.SetResult();
            }
            catch (Exception error)
            {
                completion.SetException(error);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
}
