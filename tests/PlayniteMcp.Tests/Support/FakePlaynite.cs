using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Playnite.SDK;
using Playnite.SDK.Models;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tests
{
    /// <summary>A dedicated thread with a running dispatcher, like Playnite's UI thread.</summary>
    public static class UiThread
    {
        private static readonly Lazy<Dispatcher> dispatcher = new Lazy<Dispatcher>(() =>
        {
            Dispatcher result = null;
            using (var ready = new ManualResetEventSlim())
            {
                var thread = new Thread(() =>
                {
                    result = Dispatcher.CurrentDispatcher;
                    ready.Set();
                    Dispatcher.Run();
                }) { IsBackground = true, Name = "Fake Playnite UI" };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                ready.Wait();
                return result;
            }
        });

        public static Dispatcher Dispatcher => dispatcher.Value;

        public static void Shutdown()
        {
            if (dispatcher.IsValueCreated)
            {
                dispatcher.Value.InvokeShutdown();
                dispatcher.Value.Thread.Join(5000);
            }
        }
    }

    /// <summary>In-memory collection with the same lookup and Add semantics as Playnite's ItemCollection.</summary>
    public class FakeCollection<T> : IItemCollection<T> where T : DatabaseObject
    {
        private readonly List<T> items = new List<T>();
        private readonly Func<string, T> create;

        public FakeCollection(Func<string, T> create = null) => this.create = create;

        /// <summary>Every Update call: the item, the thread, and whether a buffered update was open.</summary>
        public List<(T Item, Thread Thread, bool Buffered)> Updates { get; } = new List<(T, Thread, bool)>();
        public Func<bool> IsBuffered { get; set; } = () => false;

        public T this[Guid id] { get => Get(id); set => throw new NotSupportedException(); }
        public bool ContainsItem(Guid id) => Get(id) != null;
        public T Get(Guid id) => items.FirstOrDefault(i => i.Id == id);
        public List<T> Get(IList<Guid> ids) => ids.Select(Get).Where(i => i != null).ToList();

        public T Add(string itemName, Func<T, string, bool> existingComparer)
        {
            var existing = items.FirstOrDefault(i => existingComparer(i, itemName));
            if (existing != null)
            {
                return existing;
            }

            var item = create(itemName);
            items.Add(item);
            return item;
        }

        public T Add(string itemName) => Add(itemName, (i, n) => string.Equals(i.Name, n, StringComparison.InvariantCultureIgnoreCase));
        public void Add(T item) => items.Add(item);
        public void Add(IEnumerable<T> newItems) => items.AddRange(newItems);
        /// <summary>When it returns true for an item, Update throws as if saving it failed.</summary>
        public Func<T, bool> FailUpdate { get; set; } = _ => false;

        public void Update(T item)
        {
            if (FailUpdate(item))
            {
                throw new System.IO.IOException("Disk full");
            }

            Updates.Add((item, Thread.CurrentThread, IsBuffered()));
        }
        public int Count => items.Count;
        public bool IsReadOnly => false;
        /// <summary>Enumerate in a different order every time, as nothing guarantees Playnite's order.</summary>
        public bool ShuffleEnumeration { get; set; }

        /// <summary>Add an item between Count and CopyTo, like a library update racing ToList().</summary>
        public Func<T> GrowDuringCopy { get; set; }

        private readonly Random random = new Random(12345);

        public IEnumerator<T> GetEnumerator() =>
            (ShuffleEnumeration ? items.OrderBy(_ => random.Next()).ToList() : items.ToList()).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public bool Contains(T item) => items.Contains(item);
        public void CopyTo(T[] array, int index)
        {
            if (GrowDuringCopy != null)
            {
                items.Add(GrowDuringCopy());
            }

            items.CopyTo(array, index);
        }
        public void Dispose() { }
        public GameDatabaseCollection CollectionType => GameDatabaseCollection.Uknown;

        public event EventHandler<ItemCollectionChangedEventArgs<T>> ItemCollectionChanged { add { } remove { } }
        public event EventHandler<ItemUpdatedEventArgs<T>> ItemUpdated { add { } remove { } }

        // Not used by the plugin; throwing keeps a change in usage visible.
        public IEnumerable<T> Add(List<string> names) => throw new NotImplementedException();
        public T Add(MetadataProperty property) => throw new NotImplementedException();
        public IEnumerable<T> Add(IEnumerable<MetadataProperty> properties) => throw new NotImplementedException();
        public IEnumerable<T> Add(List<string> names, Func<T, string, bool> comparer) => throw new NotImplementedException();
        public void Update(IEnumerable<T> updated) => throw new NotImplementedException();
        /// <summary>When it returns true for an item, Remove throws as if deleting it failed.</summary>
        public Func<T, bool> FailRemove { get; set; } = _ => false;

        public bool Remove(Guid id)
        {
            var item = Get(id);
            if (item != null && FailRemove(item))
            {
                throw new System.IO.IOException("Database locked");
            }

            return items.RemoveAll(i => i.Id == id) > 0;
        }
        public bool Remove(T item) => throw new NotImplementedException();
        public bool Remove(IEnumerable<T> removed) => throw new NotImplementedException();
        public void Clear() => throw new NotImplementedException();
        public IDisposable BufferedUpdate() => throw new NotImplementedException();
        public void BeginBufferUpdate() => throw new NotImplementedException();
        public void EndBufferUpdate() => throw new NotImplementedException();
        public IEnumerable<T> GetClone() => throw new NotImplementedException();
    }

    /// <summary>A substitute Playnite API over in-memory collections. Dispose to clear Game.DatabaseReference.</summary>
    public sealed class FakePlaynite : IDisposable
    {
        private static readonly PropertyInfo databaseReference =
            typeof(Game).GetProperty("DatabaseReference", BindingFlags.Static | BindingFlags.NonPublic);

        private int bufferDepth;

        public IPlayniteAPI Api { get; } = Substitute.For<IPlayniteAPI>();
        public FakeCollection<Game> Games { get; } = new FakeCollection<Game>();
        public FakeCollection<Genre> Genres { get; } = new FakeCollection<Genre>(n => new Genre(n));
        public FakeCollection<Tag> Tags { get; } = new FakeCollection<Tag>(n => new Tag(n));
        public FakeCollection<GameFeature> Features { get; } = new FakeCollection<GameFeature>(n => new GameFeature(n));
        public FakeCollection<GameSource> Sources { get; } = new FakeCollection<GameSource>(n => new GameSource(n));
        public FakeCollection<Platform> Platforms { get; } = new FakeCollection<Platform>(n => new Platform(n));
        public FakeCollection<CompletionStatus> Statuses { get; } = new FakeCollection<CompletionStatus>(n => new CompletionStatus(n));
        public FakeCollection<Series> Series { get; } = new FakeCollection<Series>(n => new Series(n));
        public FakeCollection<Company> Companies { get; } = new FakeCollection<Company>(n => new Company(n));
        public FakeCollection<Category> Categories { get; } = new FakeCollection<Category>(n => new Category(n));
        public FakeCollection<AgeRating> AgeRatings { get; } = new FakeCollection<AgeRating>(n => new AgeRating(n));
        public FakeCollection<Region> Regions { get; } = new FakeCollection<Region>(n => new Region(n));
        public FakeCollection<Playnite.ImportExclusionItem> ImportExclusions { get; } = new FakeCollection<Playnite.ImportExclusionItem>();

        /// <summary>Playnite's file storage: AddFile copies here, GetFullFilePath and RemoveFile resolve against it.</summary>
        public string FilesDir { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PlayniteMcpTests", "files-" + Guid.NewGuid().ToString("N"));
        public List<string> RemovedFiles { get; } = new List<string>();

        /// <summary>Adds a file for a game to the fake storage and returns its database path.</summary>
        public string StoreFile(Guid gameId, byte[] content, string extension = ".png")
        {
            var databasePath = System.IO.Path.Combine(gameId.ToString(), Guid.NewGuid() + extension);
            var full = System.IO.Path.Combine(FilesDir, databasePath);
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full));
            System.IO.File.WriteAllBytes(full, content);
            return databasePath;
        }
        public ObservableCollection<NotificationMessage> Messages { get; } = new ObservableCollection<NotificationMessage>();

        /// <summary>How many buffered updates were opened, and how many are still open.</summary>
        public int BuffersOpened { get; private set; }
        public int BufferDepth => bufferDepth;

        /// <summary>Makes closing a buffered update throw, like an add-on's ItemUpdated handler failing.</summary>
        public bool ThrowWhenBufferEnds { get; set; }

        public FakePlaynite()
        {
            var db = Substitute.For<IGameDatabaseAPI>();
            db.Games.Returns(Games);
            db.Genres.Returns(Genres);
            db.Tags.Returns(Tags);
            db.Features.Returns(Features);
            db.Sources.Returns(Sources);
            db.Platforms.Returns(Platforms);
            db.CompletionStatuses.Returns(Statuses);
            db.Series.Returns(Series);
            db.Companies.Returns(Companies);
            db.Categories.Returns(Categories);
            db.AgeRatings.Returns(AgeRatings);
            db.Regions.Returns(Regions);
            db.ImportExclusions.Returns(ImportExclusions);
            db.AddFile(Arg.Any<string>(), Arg.Any<Guid>()).Returns(call =>
                StoreFile(call.ArgAt<Guid>(1), System.IO.File.ReadAllBytes(call.ArgAt<string>(0)), System.IO.Path.GetExtension(call.ArgAt<string>(0))));
            db.GetFullFilePath(Arg.Any<string>()).Returns(call => System.IO.Path.Combine(FilesDir, call.ArgAt<string>(0)));
            db.When(d => d.RemoveFile(Arg.Any<string>())).Do(call =>
            {
                RemovedFiles.Add(call.ArgAt<string>(0));
                System.IO.File.Delete(System.IO.Path.Combine(FilesDir, call.ArgAt<string>(0)));
            });
            db.BufferedUpdate().Returns(_ =>
            {
                BuffersOpened++;
                bufferDepth++;
                var scope = Substitute.For<IDisposable>();
                scope.When(s => s.Dispose()).Do(__ =>
                {
                    bufferDepth--;
                    if (ThrowWhenBufferEnds)
                    {
                        throw new InvalidOperationException("ItemUpdated handler failed");
                    }
                });
                return scope;
            });
            Games.IsBuffered = () => bufferDepth > 0;

            Api.Database.Returns(db);
            Api.MainView.UIDispatcher.Returns(UiThread.Dispatcher);
            Api.Notifications.Messages.Returns(Messages);
            databaseReference.SetValue(null, db);
        }

        public void Dispose()
        {
            databaseReference.SetValue(null, null);
            if (System.IO.Directory.Exists(FilesDir))
            {
                System.IO.Directory.Delete(FilesDir, true);
            }
        }

        public Game Game(string name, Action<Game> setup = null)
        {
            var game = new Game(name);
            setup?.Invoke(game);
            Games.Add(game);
            return game;
        }

        /// <summary>Ids for the named values, created when missing.</summary>
        public static List<Guid> Ids<T>(FakeCollection<T> collection, params string[] names) where T : DatabaseObject
        {
            return names.Select(n => collection.Add(n, (i, x) => i.Name == x).Id).ToList();
        }

        public static Guid Id<T>(FakeCollection<T> collection, string name) where T : DatabaseObject => Ids(collection, name)[0];
    }

    public static class ToolExtensions
    {
        /// <summary>Runs a tool and returns its result as the client would see it.</summary>
        public static JObject Run(this IMcpTool tool, string arguments = "{}")
        {
            return Json.Parse(JsonConvert.SerializeObject(tool.Execute(Json.Parse(arguments))));
        }
    }

    public static class Json
    {
        private static readonly JsonSerializerSettings settings = new JsonSerializerSettings { DateParseHandling = DateParseHandling.None };

        /// <summary>Parses without turning date-like strings into dates.</summary>
        public static JObject Parse(string json) => JsonConvert.DeserializeObject<JObject>(json, settings);

        public static JToken ParseToken(string json) => JsonConvert.DeserializeObject<JToken>(json, settings);

        public static string[] Strings(this JToken token) => token.Select(t => (string)t).ToArray();

        public static string Compact(this JToken token) => token.ToString(Formatting.None);
    }
}
