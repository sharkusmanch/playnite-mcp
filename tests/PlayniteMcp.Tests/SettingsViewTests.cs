using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Threading;
using Newtonsoft.Json;
using NSubstitute;
using NUnit.Framework;
using Playnite.SDK.Data;

namespace PlayniteMcp.Tests
{
    /// <summary>
    /// The settings view as Playnite shows it: the view with the view model as its DataContext, laid out without a window.
    /// Catches bindings to properties that don't exist, which WPF only reports in the debug output.
    /// </summary>
    public class SettingsViewTests
    {
        private static readonly MethodInfo initSerialization = typeof(Serialization).GetMethod("Init", BindingFlags.Static | BindingFlags.NonPublic);

        private FakePlaynite playnite;
        private TempDir data;
        private PlayniteMcpPlugin plugin;

        [SetUp]
        public void SetUp()
        {
            var serializer = Substitute.For<IDataSerializer>();
            serializer.ToJson(Arg.Any<object>(), Arg.Any<bool>()).Returns(c => JsonConvert.SerializeObject(c.ArgAt<object>(0)));
            initSerialization.Invoke(null, new object[] { serializer });
            playnite = new FakePlaynite();
            data = new TempDir();
            playnite.Api.Paths.ExtensionsDataPath.Returns(data.Path);
            plugin = new PlayniteMcpPlugin(playnite.Api);
        }

        [TearDown]
        public void TearDown()
        {
            playnite.Dispose();
            data.Dispose();
            initSerialization.Invoke(null, new object[] { null });
        }

        private void OnView(Action<McpSettingsView, McpSettingsViewModel> test)
        {
            UiThread.Dispatcher.Invoke(() =>
            {
                var model = (McpSettingsViewModel)plugin.GetSettings(false);
                var view = (McpSettingsView)plugin.GetSettingsView(false);
                view.DataContext = model;
                Layout(view);
                test(view, model);
            });
        }

        private static void Layout(FrameworkElement view)
        {
            view.Measure(new Size(800, 700));
            view.Arrange(new Rect(0, 0, 800, 700));
            view.UpdateLayout();
            // Bindings and templates finish at these priorities.
            view.Dispatcher.Invoke(DispatcherPriority.Loaded, new Action(() => { }));
        }

        private static TabControl Tabs(McpSettingsView view) => Descendants(view).OfType<TabControl>().Single();

        private static void Select(McpSettingsView view, string header)
        {
            var tabs = Tabs(view);
            tabs.SelectedItem = tabs.Items.Cast<TabItem>().Single(t => (string)t.Header == header);
            Layout(view);
        }

        /// <summary>Every element in the logical tree, also in tabs that are not shown.</summary>
        private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
        {
            yield return root;
            foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            {
                foreach (var d in Descendants(child))
                {
                    yield return d;
                }
            }
        }

        private static IEnumerable<BindingExpression> Bindings(DependencyObject element)
        {
            var values = element.GetLocalValueEnumerator();
            while (values.MoveNext())
            {
                var expression = BindingOperations.GetBindingExpression(element, values.Current.Property);
                if (expression != null)
                {
                    yield return expression;
                }
            }
        }

        /// <summary>The control whose given property is bound to the view model property <paramref name="path"/>.</summary>
        private static FrameworkElement BoundTo(McpSettingsView view, string path) =>
            Descendants(view).OfType<FrameworkElement>().Single(e => Bindings(e).Any(b => b.ParentBinding.Path?.Path == path &&
                (b.TargetProperty == ToggleButton.IsCheckedProperty || b.TargetProperty == TextBox.TextProperty)));

        [Test]
        public void Tabs_AreTheFourCategories()
        {
            OnView((view, _) => Assert.That(Tabs(view).Items.Cast<TabItem>().Select(t => (string)t.Header),
                Is.EqualTo(new[] { "Server", "Access", "Permissions", "Connect a client" })));
        }

        /// <summary>View-model properties the view doesn't show: the endpoint is only used to build the snippets.</summary>
        private static readonly string[] NotShown = { nameof(McpSettingsViewModel.Endpoint) };

        [Test]
        public void EveryBinding_ResolvesAgainstTheViewModel()
        {
            OnView((view, model) =>
            {
                // The remote panel only shows with another address; its bindings must resolve too.
                model.ListenAddress = "127.0.0.1, 100.64.0.1";
                var bound = new HashSet<string>();
                var broken = new List<string>();
                foreach (var tab in Tabs(view).Items.Cast<TabItem>().ToList())
                {
                    Select(view, (string)tab.Header);
                    foreach (var b in Descendants(tab).SelectMany(Bindings))
                    {
                        var binding = b.ParentBinding;
                        if (binding.ElementName != null || binding.RelativeSource != null || binding.Source != null)
                        {
                            continue; // not the view model: a label's target (checked below) or the theme's own bindings
                        }

                        bound.Add(b.ParentBinding.Path?.Path);
                        if (b.Status != BindingStatus.Active || !ReferenceEquals(b.DataItem, model))
                        {
                            broken.Add($"{tab.Header}: {b.Target.GetType().Name}.{b.TargetProperty.Name} -> {b.ParentBinding.Path?.Path} ({b.Status})");
                        }
                    }
                }

                Assert.That(broken, Is.Empty);
                var expected = typeof(McpSettingsViewModel).GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                    .Select(p => p.Name).Except(NotShown);
                Assert.That(bound, Is.EquivalentTo(expected), "every view-model property is shown, and nothing else is bound");
            });
        }

        [Test]
        public void EveryLabel_PointsAtItsControl()
        {
            OnView((view, _) =>
            {
                var untargeted = new List<object>();
                var count = 0;
                foreach (var tab in Tabs(view).Items.Cast<TabItem>().ToList())
                {
                    Select(view, (string)tab.Header);
                    var labels = Descendants(tab).OfType<Label>().ToList();
                    count += labels.Count;
                    untargeted.AddRange(labels.Where(l => l.Target == null).Select(l => l.Content));
                }

                Assert.That(count, Is.GreaterThanOrEqualTo(6));
                Assert.That(untargeted, Is.Empty, "a label without a target has a dead access key");
            });
        }

        [Test]
        public void DependentPermissions_AreDisabledWhileModificationsAreOff()
        {
            OnView((view, model) =>
            {
                Select(view, "Permissions");
                var dependent = new[] { "AllowGameControl", "AllowExtensionActions", "AllowExtensionIntegrations", "MaxChangesPerHour" };

                model.AllowModifications = false;
                model.AllowGameControl = true;
                Layout(view);
                Assert.That(BoundTo(view, "AllowModifications").IsEnabled, Is.True);
                Assert.That(dependent.Concat(new[] { "DefaultSteamLibrary" }).Where(p => BoundTo(view, p).IsEnabled), Is.Empty);
                Assert.That(model.AllowGameControl, Is.True, "a disabled setting keeps its value");

                model.AllowModifications = true;
                Layout(view);
                Assert.That(dependent.Where(p => !BoundTo(view, p).IsEnabled), Is.Empty);
                Assert.That(BoundTo(view, "DefaultSteamLibrary").IsEnabled, Is.True);

                model.AllowGameControl = false;
                Layout(view);
                Assert.That(BoundTo(view, "DefaultSteamLibrary").IsEnabled, Is.False, "the Steam library belongs to game control");
                Assert.That(BoundTo(view, "AllowExtensionActions").IsEnabled, Is.True);
            });
        }
    }
}
