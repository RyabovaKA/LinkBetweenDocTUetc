using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Ascon.Pilot.SDK;

namespace LinkBetweenDocTUetc
{
    [Export(typeof(IObjectChangeHandler))]
    public class AutoRelationDuplicateChangeHandler : IObjectChangeHandler
    {
        private readonly ISearchService _searchService;
        private readonly IObjectsRepository _repository;
        private readonly IObjectModifier _modifier;

        private const string RegNumberAttr = "reg_number";
        private const string InDateAttr = "in_date";
        private const string TargetTypeName = "in_doc";

        private static readonly Dictionary<Guid, CancellationTokenSource> _debounceTokens = new Dictionary<Guid, CancellationTokenSource>();
        private static readonly object _lockObject = new object();

        [ImportingConstructor]
        public AutoRelationDuplicateChangeHandler(ISearchService searchService, IObjectsRepository repository, IObjectModifier modifier)
        {
            _searchService = searchService;
            _repository = repository;
            _modifier = modifier;
        }

        public void OnChanged(IEnumerable<DataObjectChange> changes)
        {
            foreach (var change in changes)
            {
                var obj = change.New;
                if (obj == null || obj.Id == Guid.Empty) continue;
                if (obj.Type?.Name != TargetTypeName) continue;

                if (TryGetSignature(obj, out string currentSign))
                {
                    if (change.Old != null && TryGetSignature(change.Old, out string oldSign))
                    {
                        if (oldSign == currentSign) continue;
                    }

                    CancellationTokenSource newCts;

                    lock (_lockObject)
                    {
                        if (_debounceTokens.TryGetValue(obj.Id, out var oldCts))
                        {
                            try { oldCts.Cancel(); } catch (ObjectDisposedException) { }
                            try { oldCts.Dispose(); } catch { }
                        }

                        newCts = new CancellationTokenSource();
                        _debounceTokens[obj.Id] = newCts;
                    }

                    var objectId = obj.Id;
                    var expectedSign = currentSign;
                    var dispatcher = Dispatcher.CurrentDispatcher;

                    Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(2500, newCts.Token);

                            if (!newCts.Token.IsCancellationRequested)
                            {
                                await ProcessLinkingDelayedAsync(objectId, expectedSign, dispatcher);
                            }
                        }
                        catch (TaskCanceledException)
                        {
                        }
                        finally
                        {
                            lock (_lockObject)
                            {
                                if (_debounceTokens.TryGetValue(objectId, out var currentCts) && currentCts == newCts)
                                {
                                    _debounceTokens.Remove(objectId);
                                }
                            }
                            try { newCts.Dispose(); } catch { }
                        }
                    });
                }
            }
        }

        private async Task ProcessLinkingDelayedAsync(Guid currentId, string expectedSign, Dispatcher dispatcher)
        {
            try
            {
                var currentObjWaiter = new ObjectsTaskObserver(1);
                using (_repository.SubscribeObjects(new[] { currentId }).Subscribe(currentObjWaiter))
                {
                    var currentObjs = await currentObjWaiter.Task;
                    var currentObj = currentObjs.FirstOrDefault();

                    if (currentObj == null || currentObj.Type?.Name != TargetTypeName) return;
                    if (!TryGetSignature(currentObj, out string actualSign) || actualSign != expectedSign) return;

                    currentObj.Attributes.TryGetValue(RegNumberAttr, out var regNumObj);
                    currentObj.Attributes.TryGetValue(InDateAttr, out var dateObj);

                    if (!(dateObj is DateTime date)) return;

                    string shortNumber = NormalizeNumber(regNumObj?.ToString());
                    if (string.IsNullOrEmpty(shortNumber)) return;

                    var qBuilder = _searchService.GetObjectQueryBuilder();
                    var searchStart = date.Date.AddDays(-1).ToUniversalTime();
                    var searchEnd = date.Date.AddDays(2).ToUniversalTime();
                    string escapedSearchNumber = EscapeLuceneCharacters(shortNumber) + "*";

                    qBuilder
                        .Must(AttributeFields.String(RegNumberAttr).Be(escapedSearchNumber))
                        .Must(AttributeFields.DateTime(InDateAttr).BeInRange(searchStart, searchEnd))
                        .MaxResults(50);

                    var searchWaiter = new SearchTaskObserver();
                    using (_searchService.Search(qBuilder).Subscribe(searchWaiter))
                    {
                        var searchResult = await searchWaiter.Task;
                        if (searchResult?.Result == null) return;

                        var targetIds = searchResult.Result.Where(id => id != currentObj.Id).ToArray();
                        if (!targetIds.Any()) return;

                        var objectsWaiter = new ObjectsTaskObserver(targetIds.Length);
                        using (_repository.SubscribeObjects(targetIds).Subscribe(objectsWaiter))
                        {
                            var foundObjects = await objectsWaiter.Task;
                            var linksToCreate = new List<Tuple<Guid, Guid>>();

                            foreach (var foundObj in foundObjects)
                            {
                                if (foundObj == null || foundObj.Type?.Name != TargetTypeName) continue;

                                foundObj.Attributes.TryGetValue(RegNumberAttr, out var foundRegNumObj);
                                string foundBase = NormalizeNumber(foundRegNumObj?.ToString());

                                if (shortNumber != foundBase) continue;

                                if (TryGetSignature(foundObj, out string foundSign) && foundSign == actualSign)
                                {
                                    if (!currentObj.Relations.Any(r => r.TargetId == foundObj.Id))
                                    {
                                        linksToCreate.Add(Tuple.Create(currentObj.Id, foundObj.Id));
                                    }
                                }
                            }

                            if (linksToCreate.Any())
                            {
                                dispatcher.BeginInvoke(new Action(() =>
                                {
                                    try
                                    {
                                        foreach (var link in linksToCreate)
                                        {
                                            var relationId = Guid.NewGuid();
                                            _modifier.CreateLink(
                                                new Relation { Id = relationId, TargetId = link.Item2, Type = ObjectRelationType.Custom, Name = "Авто-связь" },
                                                new Relation { Id = relationId, TargetId = link.Item1, Type = ObjectRelationType.Custom, Name = "Авто-связь" });
                                        }

                                        _modifier.Apply();
                                        Debug.WriteLine($"[AutoLink] Первичное связывание выполнено. Создано: {linksToCreate.Count}");
                                    }
                                    catch (Exception ex)
                                    {
                                        Debug.WriteLine($"[AutoLink] Ошибка фиксации связей: {ex.Message}");
                                    }
                                }), DispatcherPriority.Background);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[AutoLink] Ошибка обработки: {ex.Message}");
            }
        }

        #region Вспомогательные методы

        public static string NormalizeNumber(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return string.Empty;
            return raw.Split('/')[0].Replace("№", "").Trim();
        }

        public static bool TryGetSignature(IDataObject obj, out string sign)
        {
            sign = string.Empty;
            if (obj != null && obj.Attributes != null &&
                obj.Attributes.TryGetValue(RegNumberAttr, out var n) &&
                obj.Attributes.TryGetValue(InDateAttr, out var d) && d is DateTime dt)
            {
                string num = NormalizeNumber(n?.ToString());
                if (!string.IsNullOrEmpty(num))
                {
                    sign = $"{num}_{dt:yyyyMMdd}";
                    return true;
                }
            }
            return false;
        }

        private static string EscapeLuceneCharacters(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;

            string cleanText = text.Replace("№", "").Trim();
            var sb = new StringBuilder();
            char[] luceneSpecialChars = { '+', '-', '&', '|', '!', '(', ')', '{', '}', '[', ']', '^', '"', '~', '*', '?', ':', '\\', '/' };

            foreach (char c in cleanText)
            {
                if (luceneSpecialChars.Contains(c))
                {
                    sb.Append('\\');
                }
                sb.Append(c);
            }

            return sb.ToString();
        }

        #endregion

        #region Наблюдатели (Observer)

        private class SearchTaskObserver : IObserver<ISearchResult>
        {
            private readonly TaskCompletionSource<ISearchResult> _tcs = new TaskCompletionSource<ISearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly System.Timers.Timer _safetyTimer;

            public Task<ISearchResult> Task => _tcs.Task;

            public SearchTaskObserver()
            {
                _safetyTimer = new System.Timers.Timer(2000);
                _safetyTimer.Elapsed += (s, e) => _tcs.TrySetResult(null);
                _safetyTimer.AutoReset = false;
                _safetyTimer.Start();
            }

            public void OnNext(ISearchResult value)
            {
                if (value != null)
                {
                    _safetyTimer.Stop();
                    _tcs.TrySetResult(value);
                }
            }
            public void OnError(Exception error) { _safetyTimer.Stop(); _tcs.TrySetException(error); }
            public void OnCompleted() { _safetyTimer.Stop(); }
        }

        private class ObjectsTaskObserver : IObserver<IDataObject>
        {
            private readonly TaskCompletionSource<List<IDataObject>> _tcs = new TaskCompletionSource<List<IDataObject>>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly List<IDataObject> _objects = new List<IDataObject>();
            private readonly int _expectedCount;
            private readonly System.Timers.Timer _timeoutTimer;

            public Task<List<IDataObject>> Task => _tcs.Task;

            public ObjectsTaskObserver(int expectedCount)
            {
                _expectedCount = expectedCount;
                _timeoutTimer = new System.Timers.Timer(400);
                _timeoutTimer.Elapsed += (s, e) => Complete();
                _timeoutTimer.AutoReset = false;
                _timeoutTimer.Start();
            }

            public void OnNext(IDataObject value)
            {
                if (value != null)
                {
                    lock (_objects)
                    {
                        _objects.Add(value);
                        if (_objects.Count >= _expectedCount)
                        {
                            Complete();
                        }
                    }
                }
            }

            public void OnError(Exception error) { _timeoutTimer.Stop(); _tcs.TrySetException(error); }
            public void OnCompleted() => Complete();

            private void Complete()
            {
                _timeoutTimer?.Stop();
                _timeoutTimer?.Dispose();
                lock (_objects)
                {
                    _tcs.TrySetResult(_objects.ToList());
                }
            }
        }

        #endregion
    }
}