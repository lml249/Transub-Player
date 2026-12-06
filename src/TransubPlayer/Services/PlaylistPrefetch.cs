using System.IO;
using TransubPlayer.Localization;

namespace TransubPlayer.Services;

/// <summary>
/// Sequentially pre-runs ASR (and optional MT) for upcoming playlist items when the live job is idle.
/// Shares the same engine session as live preview — never overlaps a live job.
/// </summary>
internal sealed class PlaylistPrefetch
{
    private const int MaxQueue = 24;
    private static readonly object s_translationCacheLock = new();

    private readonly AppSettings _settings;
    private readonly AsrPipeline _engine;
    private readonly Action<string> _status;
    private readonly Action<string> _log;
    private readonly Func<string, SceneProfile> _resolveScene;
    private readonly Func<CancellationToken, Task> _ensureTranslate;
    private readonly Func<bool> _translateWanted;
    private readonly Func<string?> _liveMediaPath;
    private readonly Func<bool>? _isTranslateReady;
    private readonly Func<long>? _getTranslateEpoch;
    private readonly Func<long, long, ExternalTranslateConfig, bool, bool>? _onExternalTranslateFailed;
    private readonly Action? _onExternalTranslateSucceeded;
    private readonly object _gate = new();
    private readonly Queue<string> _queue = new();
    private CancellationTokenSource? _cts;
    private bool _pumping;
    private volatile bool _liveBusy;
    private int _liveBusyEpoch;
    private readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);
    private string? _runningPath;

    public event Action<PrefetchUiState>? Changed;

    public PlaylistPrefetch(
        AppSettings settings,
        AsrPipeline engine,
        Action<string> status,
        Action<string> log,
        Func<string, SceneProfile> resolveScene,
        Func<CancellationToken, Task> ensureTranslate,
        Func<bool> translateWanted,
        Func<string?> liveMediaPath,
        Func<bool>? isTranslateReady = null,
        Func<long>? getTranslateEpoch = null,
        Func<long, long, ExternalTranslateConfig, bool, bool>? onExternalTranslateFailed = null,
        Action? onExternalTranslateSucceeded = null)
    {
        _settings = settings;
        _engine = engine;
        _status = status;
        _log = log;
        _resolveScene = resolveScene;
        _ensureTranslate = ensureTranslate;
        _translateWanted = translateWanted;
        _liveMediaPath = liveMediaPath;
        _isTranslateReady = isTranslateReady;
        _getTranslateEpoch = getTranslateEpoch;
        _onExternalTranslateFailed = onExternalTranslateFailed;
        _onExternalTranslateSucceeded = onExternalTranslateSucceeded;
    }

    public bool IsLiveBusy => _liveBusy;

    public bool IsRunning(string path)
    {
        var running = _runningPath;
        return running is not null
               && string.Equals(running, path, StringComparison.OrdinalIgnoreCase);
    }

    public bool IsQueued(string path)
    {
        lock (_gate)
            return _queue.Any(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
    }

    public bool IsFailed(string path)
    {
        lock (_gate)
            return _failed.Contains(path);
    }

    private void Notify(PrefetchUiKind kind, string? path = null)
    {
        int count;
        lock (_gate) count = _queue.Count;
        try { Changed?.Invoke(new PrefetchUiState(kind, path, count)); }
        catch { /* UI */ }
    }

    /// <summary>Mark live preview as owning the engine. Returns an epoch for <see cref="ReleaseLiveBusy"/>.</summary>
    public int EnterLiveBusy()
    {
        var epoch = Interlocked.Increment(ref _liveBusyEpoch);
        _liveBusy = true;
        try { _cts?.Cancel(); } catch { /* stop in-flight prefetch */ }
        return epoch;
    }

    /// <summary>Clear live busy only if this epoch is still current (ignores stale onFinished).</summary>
    public void ReleaseLiveBusy(int epoch)
    {
        if (Volatile.Read(ref _liveBusyEpoch) != epoch)
            return;
        _liveBusy = false;
        _ = PumpAsync();
    }

    /// <summary>Unconditional busy flag (prefer <see cref="EnterLiveBusy"/> / <see cref="ReleaseLiveBusy"/>).</summary>
    public void SetLiveBusy(bool busy)
    {
        if (busy)
            EnterLiveBusy();
        else
            ReleaseLiveBusy(Volatile.Read(ref _liveBusyEpoch));
    }

    public void Enqueue(IEnumerable<string> paths)
    {
        if (!_settings.PrefetchPlaylistSubtitles) return;
        // Align with open-path: no auto transcription → no background ASR.
        if (!_settings.AutoStartPreview) return;
        var added = 0;
        lock (_gate)
        {
            foreach (var raw in paths)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string path;
                try { path = Path.GetFullPath(raw); }
                catch { continue; }

                if (!File.Exists(path)) continue;
                if (PreviewPaths.HasReadyAsr(path)) continue;
                if (_settings.PreferExternalSubtitle
                    && SubtitleFile.FindExistingSubtitle(path) is not null)
                    continue;
                if (_queue.Any(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase))) continue;
                var live = _liveMediaPath();
                if (live is not null && string.Equals(live, path, StringComparison.OrdinalIgnoreCase))
                    continue;

                while (_queue.Count >= MaxQueue)
                    _queue.Dequeue();

                _queue.Enqueue(path);
                added++;
            }
        }

        if (added > 0)
        {
            int count;
            lock (_gate) count = _queue.Count;
            _log($"列表预生成排队 +{added} · 待 {count}");
            Notify(PrefetchUiKind.Queued);
            _ = PumpAsync();
        }
    }

    public void Cancel()
    {
        lock (_gate) _queue.Clear();
        _runningPath = null;
        try { _cts?.Cancel(); } catch { /* ignore */ }
        Notify(PrefetchUiKind.Idle);
    }

    public async Task StopAsync(int waitMs = 2000)
    {
        Cancel();
        // Shutdown may pass 30s — keep the clamp high enough for a stuck Whisper window.
        var deadline = DateTime.UtcNow.AddMilliseconds(Math.Clamp(waitMs, 200, 60_000));
        while (DateTime.UtcNow < deadline)
        {
            lock (_gate)
            {
                if (!_pumping) return;
            }

            await Task.Delay(40).ConfigureAwait(false);
        }
    }

    public void Dispose() => Cancel();

    private async Task PumpAsync()
    {
        if (!_settings.PrefetchPlaylistSubtitles) return;
        lock (_gate)
        {
            if (_pumping || _liveBusy) return;
            _pumping = true;
        }

        var prev = Interlocked.Exchange(ref _cts, new CancellationTokenSource());
        try { prev?.Cancel(); } catch { /* ignore */ }
        // Dispose previous only after it was cancelled and this pump owns the slot (!_pumping was false).
        try { prev?.Dispose(); } catch { /* ignore */ }
        var ct = _cts!.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (_liveBusy || !_settings.PrefetchPlaylistSubtitles)
                    break;

                // Serialize with any live/orphan Whisper wind-down before starting the next file.
                if (_engine.HasActiveJob)
                {
                    try
                    {
                        await _engine.WaitUntilIdleAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _log("列表预生成等待引擎空闲：" + ex.Message);
                        break;
                    }

                    if (_liveBusy || ct.IsCancellationRequested)
                        break;
                }

                string? next = null;
                lock (_gate)
                {
                    while (_queue.Count > 0)
                    {
                        var candidate = _queue.Dequeue();
                        var live = _liveMediaPath();
                        if (live is not null && string.Equals(live, candidate, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (PreviewPaths.HasReadyAsr(candidate))
                            continue;
                        next = candidate;
                        break;
                    }
                }

                if (next is null)
                {
                    Notify(PrefetchUiKind.Idle);
                    break;
                }

                try
                {
                    _runningPath = next;
                    Notify(PrefetchUiKind.Running, next);
                    await PrefetchOneAsync(next, ct).ConfigureAwait(false);
                    _runningPath = null;
                    if (PreviewPaths.HasReadyAsr(next))
                        Notify(PrefetchUiKind.Ready, next);
                }
                catch (OperationCanceledException)
                {
                    _runningPath = null;
                    // Do not re-queue when live took the engine — avoids cancel thrash on rapid next/prev.
                    if (!_liveBusy)
                    {
                        lock (_gate)
                        {
                            if (!PreviewPaths.HasReadyAsr(next)
                                && !_queue.Any(p => string.Equals(p, next, StringComparison.OrdinalIgnoreCase)))
                                _queue.Enqueue(next);
                        }
                    }

                    break;
                }
                catch (Exception ex)
                {
                    _runningPath = null;
                    lock (_gate) _failed.Add(next);
                    Notify(PrefetchUiKind.Failed, next);
                    _log($"列表预生成失败 · {Path.GetFileName(next)} · {ex.Message}");
                }
            }
        }
        finally
        {
            lock (_gate) _pumping = false;
        }
    }

    private async Task PrefetchOneAsync(string mediaPath, CancellationToken ct)
    {
        var name = Path.GetFileName(mediaPath);
        if (!_settings.AutoStartPreview)
        {
            _log($"列表预生成跳过 · 未开自动原文提取 · {name}");
            return;
        }

        if (_settings.PreferExternalSubtitle
            && SubtitleFile.FindExistingSubtitle(mediaPath) is not null)
        {
            _log($"列表预生成跳过 · 已有外挂字幕 · {name}");
            return;
        }

        _status($"列表预生成 · {name}");
        _log($"列表预生成开始 · {name}");

        await _engine.EnsureReadyAsync(ct).ConfigureAwait(false);
        var packs = await _engine.EnsureAsrModelAsync(ct).ConfigureAwait(false);
        var scene = _resolveScene(mediaPath);
        var asr = SceneProfiles.PickAsr(_settings.AsrModel, packs, scene.Language);
        var outDir = PreviewPaths.OutDir(mediaPath);
        Directory.CreateDirectory(outDir);
        var body = new AsrJobRequest(mediaPath, outDir, scene.Language, asr, scene.ContentProfile);
        var ok = await _engine.RunJobAndWaitAsync(body, ct, shouldAbort: () => _liveBusy).ConfigureAwait(false);
        if (!ok)
        {
            lock (_gate) _failed.Add(mediaPath);
            Notify(PrefetchUiKind.Failed, mediaPath);
            _log($"列表预生成未完成 · {name}");
            return;
        }

        lock (_gate) _failed.Remove(mediaPath);

        PreviewPaths.MarkAsrDone(mediaPath);

        var route = MtRoute.Resolve(scene.Language, _settings.TranslateTarget, scene.ContentProfile);
        var ext = _settings.GetExternalTranslateConfig();
        if (_translateWanted()
            && MtRoute.WantsTranslation(route)
            && _settings.TranslateEnabled
            && (ext.Enabled
                || TranslateModels.SupportsRoute(_settings.TranslateModelId, route)))
        {
            try
            {
                await PrefetchTranslateAsync(mediaPath, scene, route, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log($"列表预生成翻译跳过 · {name} · {ex.Message}");
            }
        }

        _status($"列表预生成完成 · {name}");
        _log($"列表预生成完成 · {name}");
    }

    private async Task PrefetchTranslateAsync(string mediaPath, SceneProfile scene, MtRoute route, CancellationToken ct)
    {
        var source = PreviewPaths.SourceSrt(mediaPath);
        var cues = SubtitleFile.ParseSrt(source);
        PreviewTextSanitize.CleanAsrCues(cues, _settings, scene.ContentProfile);
        if (cues.Count == 0) return;

        var startExt = _settings.GetExternalTranslateConfig();
        var startTarget = TranslateTargets.Normalize(route.Target);
        bool HasConfigDrifted() =>
            !_settings.TranslateEnabled
            || !string.Equals(
                TranslateTargets.Normalize(_settings.TranslateTarget),
                startTarget,
                StringComparison.OrdinalIgnoreCase)
            || ExternalTranslateConfig.HasEffectiveChange(startExt, _settings.GetExternalTranslateConfig());

        await _ensureTranslate(ct).ConfigureAwait(false);
        if (_isTranslateReady is not null && !_isTranslateReady())
        {
            _log("列表预生成翻译跳过：翻译服务未就绪或已熔断");
            return;
        }

        ApplyTranslationCache(cues, mediaPath, startTarget);
        foreach (var c in cues)
        {
            if (!string.IsNullOrWhiteSpace(c.Zh)
                && (PreviewTextSanitize.IsPlaceholderText(c.Zh)
                    || PreviewTextSanitize.LooksLikeWrongTargetScript(c.Zh, startTarget)))
            {
                c.Zh = null;
            }
        }

        var cachedZh = new Dictionary<Cue, string>(ReferenceEqualityComparer.Instance);
        foreach (var c in cues)
        {
            if (!string.IsNullOrWhiteSpace(c.Zh))
                cachedZh[c] = c.Zh;
        }

        var batch = startExt.Enabled ? 20 : 8;
        var work = cues
            .Where(c => string.IsNullOrWhiteSpace(c.Zh) && !PreviewTextSanitize.IsPlaceholderText(c.Text))
            .ToList();
        var translatedAny = false;
        for (var i = 0; i < work.Count; i += batch)
        {
            ct.ThrowIfCancellationRequested();
            if (HasConfigDrifted())
            {
                _log("列表预生成翻译已中断：翻译设置已变更");
                return;
            }

            if (_isTranslateReady is not null && !_isTranslateReady())
            {
                _log("列表预生成翻译已中断：翻译服务未就绪或已熔断");
                break;
            }

            var curExt = _settings.GetExternalTranslateConfig();
            var curExtVersion = _settings.ExternalTranslateVersion;
            var batchEpoch = _getTranslateEpoch?.Invoke() ?? 0;
            if (curExt.Enabled && !TranslateClient.IsExternalApiConfigured(curExt))
            {
                _log("列表预生成翻译已中断：外部翻译 API 未配置完整");
                return;
            }

            var slice = work.Skip(i).Take(batch).ToList();
            if (slice.Count == 0) continue;
            using var translate = curExt.Enabled
                ? TranslateClient.ForConfig(curExt)
                : TranslateClient.ForUrl(_settings.TranslateUrl);
            string raw;
            try
            {
                raw = await translate.TranslateBatchAsync(
                    slice.Select(c => c.Text).ToList(), ct, route, scene.ContentProfile, _settings.TranslateModelId)
                    .ConfigureAwait(false);
            }
            catch (ExternalTranslateException ex) when (curExt.Enabled)
            {
                _onExternalTranslateFailed?.Invoke(batchEpoch, curExtVersion, curExt, ex.IsFatal);
                _log($"列表预生成外部翻译失败：{ex.Message}");
                break;
            }

            var map = TranslateClient.ParseNumbered(raw, slice.Count);
            if (curExt.Enabled)
            {
                if (map.Count == 0)
                {
                    var tripped = _onExternalTranslateFailed?.Invoke(batchEpoch, curExtVersion, curExt, false) ?? false;
                    if (tripped)
                        break;
                    continue;
                }

                var nowExt = _settings.GetExternalTranslateConfig();
                if (nowExt.Enabled
                    && _settings.ExternalTranslateVersion == curExtVersion
                    && !ExternalTranslateConfig.HasEffectiveChange(curExt, nowExt))
                {
                    _onExternalTranslateSucceeded?.Invoke();
                }
            }
            for (var j = 0; j < slice.Count; j++)
            {
                if (!map.TryGetValue(j + 1, out var zh) || string.IsNullOrWhiteSpace(zh)) continue;
                zh = PreviewTextSanitize.SanitizeMt(zh, slice[j].Text, _settings, scene.ContentProfile);
                if (!PreviewTextSanitize.IsPlaceholderText(zh)
                    && !PreviewTextSanitize.LooksLikeWrongTargetScript(zh, startTarget))
                {
                    slice[j].Zh = zh;
                    translatedAny = true;
                }
            }
        }

        if (HasConfigDrifted())
        {
            _log("列表预生成翻译已放弃写盘：翻译设置已变更");
            return;
        }

        if (!translatedAny)
        {
            if (work.Count > 0 || !cues.Any(c => !string.IsNullOrWhiteSpace(c.Zh)))
                return;

            SubtitleFile.WriteDisplaySrt(PreviewPaths.TranslatedPreviewSrt(mediaPath, startTarget), cues, SubtitleDisplayMode.Zh);
            SubtitleFile.WriteDisplaySrt(PreviewPaths.DualSrt(mediaPath), cues, SubtitleDisplayMode.Dual);
            SubtitleFile.WriteDisplaySrt(PreviewPaths.DisplaySrt(mediaPath), cues, SubtitleDisplayMode.Zh);
            return;
        }

        PreviewTextSanitize.UnstickCrossCue(cues, _settings);
        foreach (var c in cues)
        {
            if (PreviewTextSanitize.IsPlaceholderText(c.Zh) && !string.IsNullOrWhiteSpace(c.Zh))
                c.Zh = null;
        }

        foreach (var (cue, prevZh) in cachedZh)
        {
            if (string.IsNullOrWhiteSpace(cue.Zh))
                cue.Zh = prevZh;
        }

        var hasNewEffectiveZh = cues.Any(c => !cachedZh.ContainsKey(c) && !string.IsNullOrWhiteSpace(c.Zh));
        if (!hasNewEffectiveZh)
            return;

        ApplyTranslationCache(cues, mediaPath, startTarget, onlyMissing: true);
        SaveTranslationCache(mediaPath, startTarget, cues);
        SubtitleFile.WriteDisplaySrt(PreviewPaths.TranslatedPreviewSrt(mediaPath, startTarget), cues, SubtitleDisplayMode.Zh);
        SubtitleFile.WriteDisplaySrt(PreviewPaths.DualSrt(mediaPath), cues, SubtitleDisplayMode.Dual);
        SubtitleFile.WriteDisplaySrt(PreviewPaths.DisplaySrt(mediaPath), cues, SubtitleDisplayMode.Zh);
    }

    public static void SaveTranslationCache(string mediaPath, string? translateTarget, IReadOnlyList<Cue> cues)
    {
        try
        {
            var path = PreviewPaths.TranslationCachePath(mediaPath, translateTarget);
            lock (s_translationCacheLock)
            {
                var orderedKeys = new List<(string Start, string Text)>();
                var merged = new Dictionary<(string Start, string Text), string>();

                if (File.Exists(path))
                {
                    foreach (var line in File.ReadAllLines(path))
                    {
                        var parts = line.Split('\t');
                        if (parts.Length < 3 || string.IsNullOrWhiteSpace(parts[2])) continue;
                        var key = (parts[0], parts[1]);
                        if (!merged.ContainsKey(key))
                            orderedKeys.Add(key);
                        merged[key] = parts[2];
                    }
                }

                foreach (var c in cues)
                {
                    if (string.IsNullOrWhiteSpace(c.Zh)) continue;
                    var key = ($"{c.Start:0.00}", c.Text.Replace('\t', ' '));
                    if (!merged.ContainsKey(key))
                        orderedKeys.Add(key);
                    merged[key] = c.Zh.Replace('\t', ' ');
                }

                var lines = orderedKeys.Select(k => $"{k.Start}\t{k.Text}\t{merged[k]}");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var tmp = path + ".tmp";
                File.WriteAllLines(tmp, lines);
                File.Move(tmp, path, overwrite: true);
            }
        }
        catch
        {
            // ignore
        }
    }

    public static void ApplyTranslationCache(
        List<Cue> cues,
        string mediaPath,
        string? translateTarget,
        bool onlyMissing = false)
    {
        try
        {
            var path = PreviewPaths.TranslationCachePath(mediaPath, translateTarget);
            string[] lines;
            lock (s_translationCacheLock)
            {
                if (!File.Exists(path)) return;
                lines = File.ReadAllLines(path);
            }

            var normTarget = string.IsNullOrWhiteSpace(translateTarget)
                ? null
                : TranslateTargets.Normalize(translateTarget);
            var map = new Dictionary<(string Start, string Text), string>();
            foreach (var line in lines)
            {
                var parts = line.Split('\t');
                if (parts.Length < 3 || string.IsNullOrWhiteSpace(parts[2])) continue;
                map[(parts[0], parts[1])] = parts[2];
            }

            foreach (var c in cues)
            {
                if (onlyMissing && !string.IsNullOrWhiteSpace(c.Zh)) continue;
                var key = ($"{c.Start:0.00}", c.Text.Replace('\t', ' '));
                if (!map.TryGetValue(key, out var zh)) continue;
                if (onlyMissing
                    && (PreviewTextSanitize.IsPlaceholderText(zh)
                        || (normTarget is not null && PreviewTextSanitize.LooksLikeWrongTargetScript(zh, normTarget))))
                    continue;
                c.Zh = zh;
            }
        }
        catch
        {
            // ignore
        }
    }
}
