using System;
using System.Threading;
using System.Threading.Tasks;
using Gsplat;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace DynGsplat
{
    [ExecuteAlways]
    [RequireComponent(typeof(AudioSource))]
    public class DynGsplatRenderer : MonoBehaviour, IGsplat
    {
        struct Block
        {
            public DynGplatBlockAsset Asset;
            public AsyncOperationHandle<DynGplatBlockAsset> Handle;
        }

        public AssetReferenceT<DynGsplatAsset> AssetRef;
        public bool AsyncLoading = true;
        public bool Streaming = true;
        public bool IsPlaying = true;
        // A tour can slow the performance independently from Unity's camera clock.
        public float PlaybackRate { get; private set; } = 1f;
        public float PlaybackTime => m_currentTime;
        public float InterpolationAlpha { get; private set; }
        public bool UsedSafeFrameFallback { get; private set; }
        public int UnsafeTransitionCount { get; private set; }
        public float InterpolationCorrespondenceRms { get; private set; }
        uint m_slowCheckedFrame = uint.MaxValue;
        bool m_slowCorrespondenceValid;
        ComputeShader m_slowBlendShader;
        GraphicsBuffer[] m_slowInputs;
        uint m_slowFrame = uint.MaxValue;
        int m_slowCount;
        bool m_slowApplied;
        public void SetPlaybackRate(float rate, ComputeShader interpolationShader = null)
        {
            PlaybackRate = Mathf.Clamp(rate,.05f,2f);
            if (interpolationShader != null) m_slowBlendShader=interpolationShader;
        }

        bool m_bulletTimePaused;
        public bool IsBulletTimePaused => m_bulletTimePaused;
        bool m_bulletAudioWasPlaying;
        public void SetBulletTimePaused(bool paused)
        {
            SetBulletTimePaused(paused,true);
        }
        public bool HoldFrameInCurrentBlock(float seconds,bool pauseAudio=true)
        {
            bool exact=false;
            if(Valid && m_asset.FPS>0) {
                float time=Mathf.Clamp(seconds,0f,m_asset.Duration-.0001f);
                uint frame=(uint)(time*m_asset.FPS);
                if(frame/m_asset.BlockSize==CurrentBlockIndex) {
                    m_currentTime=time;CurrentFrame=frame;exact=true;
                }
            }
            SetBulletTimePaused(true,pauseAudio);
            return exact;
        }
        public void SetBulletTimePaused(bool paused,bool pauseAudio)
        {
            if (m_bulletTimePaused == paused) return;
            m_bulletTimePaused = paused;
            if (paused) {
                m_bulletAudioWasPlaying = pauseAudio && m_audioSource != null && m_audioSource.isPlaying;
                if (m_bulletAudioWasPlaying) m_audioSource.Pause();
            } else if (m_bulletAudioWasPlaying && m_audioSource != null) {
                m_audioSource.UnPause();
                m_bulletAudioWasPlaying = false;
            }
        }

        public bool GammaToLinear;

        [Header("Music")]
        // 与 Gaussian 序列同步播放的音乐。AudioSource.loop=false:不在一个动画
        // 周期内自循环,只在动画循环边界(m_currentTime wrap 到 0)重启。
        //   - 音乐时长 > 动画时长:循环边界 Stop(),余下截断;
        //   - 音乐时长 < 动画时长:AudioSource 自然播完,沉默直到循环边界。
        public AudioClip MusicClip;
        public bool PlayMusic = true;
        [Tooltip("正数:音乐延迟开始(动画前段无声);负数:动画开始时音乐已处于中间(音乐'早'于动画)。单位:秒。")]
        public float MusicStartOffset = 0f;

        [Header("Stage Audio")]
        [Tooltip("舞台 MeshCollider。XR 头显 transform 落入其世界 AABB 时使用 OnStageVolume,否则 OffStageVolume。")]
        public Collider StageCollider;
        [Tooltip("XR 头显(角色代表点)的 transform。每帧用它的 world position 与 StageCollider.bounds 比对。")]
        public Transform XrHeadTransform;
        [Tooltip("舞台边缘的容差(米)。把 AABB 在 XZ 平面上各向外扩展这么多,站在舞台边缘外一小段距离仍算'在台上',避免刚好踩在边缘时音量掉到 OffStage。")]
        public float StageEdgeMargin = 0.6f;
        [Range(0f, 1f)] public float OnStageVolume = 1.0f;
        [Range(0f, 1f)] public float OffStageVolume = 0.3f;

        string m_prevAssetGUID;

        ComputeShader ComputeShader => DynGsplatSettings.Instance.ComputeShader;

        DynGsplatAsset m_asset;
        GsplatRendererImpl m_renderer;
        AsyncOperationHandle<DynGsplatAsset> m_assetHandle;
        Block[] m_blocks;
        CancellationTokenSource m_tokenSource;
        // Cancellation source for the most-recent LoadBlockAsync, so UnloadAsset can cancel
        // an in-flight block load before it writes back into a stale m_blocks array
        // (which would leak the Addressables handle and its ScriptableObject).
        CancellationTokenSource m_blockLoadTokenSource;
        // Reentrancy guard for the renderer being torn down.
        bool m_disposing;
        // 同步播放的音乐源。loop=false — 不在动画周期内自循环,跟随动画循环边界重启。
        AudioSource m_audioSource;

        public ISorterResource SorterResource => m_renderer.SorterResource;

        GraphicsBuffer m_opacityBuffer;
        GraphicsBuffer m_canonicalIndex;
        GraphicsBuffer m_residualIndex;
        GraphicsBuffer m_codebookColor;
        GraphicsBuffer m_codebookSH1;
        GraphicsBuffer m_codebookSH2;
        GraphicsBuffer m_codebookSH3;

        public uint CurrentFrame { get; private set; }
        float m_currentTime = 0;
        uint m_prevFrame = uint.MaxValue;

        const uint k_slidingWindowSize = 2;
        uint m_slidingWindowIndex = k_slidingWindowSize - 1;
        uint CurrentBlockIndex => CurrentFrame / m_asset.BlockSize;
        uint CurrentLocalFrameIndex => CurrentFrame % m_asset.BlockSize;

        DynGplatBlockAsset CurrentBlock =>
#if UNITY_EDITOR
            m_blocks[Streaming && Application.isPlaying ? m_slidingWindowIndex : CurrentBlockIndex].Asset;
#else
            m_blocks[Streaming ? m_slidingWindowIndex : CurrentBlockIndex].Asset;
#endif

        DynGsplatFrameAsset CurrentFrameAsset => CurrentBlock.Frames[CurrentLocalFrameIndex];

        public bool Valid =>
            AssetRef != null &&
            m_asset &&
            m_blocks != null &&
            CurrentBlock &&
            m_renderer != null;

        public uint SplatCount => m_asset ? m_asset.SplatCount : 0;

        static readonly int k_splatCount = Shader.PropertyToID("_SplatCount");
        static readonly int k_colorBuffer = Shader.PropertyToID("_ColorBuffer");
        static readonly int k_shBuffer = Shader.PropertyToID("_SHBuffer");
        static readonly int k_opacityBuffer = Shader.PropertyToID("_OpacityBuffer");
        static readonly int k_canonicalIndex = Shader.PropertyToID("_CanonicalIndex");
        static readonly int k_residualIndex = Shader.PropertyToID("_ResidualIndex");
        static readonly int k_codebookColor = Shader.PropertyToID("_CodebookColor");
        static readonly int k_codebookSH1 = Shader.PropertyToID("_CodebookSH1");
        static readonly int k_codebookSH2 = Shader.PropertyToID("_CodebookSH2");
        static readonly int k_codebookSH3 = Shader.PropertyToID("_CodebookSH3");
        static readonly int k_localFrame = Shader.PropertyToID("_LocalFrame");
        static readonly int k_blockSize = Shader.PropertyToID("_BlockSize");

        const int k_groupSize = 1024;
        int m_kernelUpdateOpacity = -1;
        int m_kernelLoadBlockData = -1;
        int m_kernelUpdateBlockData = -1;

        async Task LoadAssetAsync(CancellationToken token)
        {
            try
            {
                m_asset = (DynGsplatAsset)AssetRef.Asset;
                if (!m_asset)
                {
                    // Dispose any stale asset handle before allocating a new one.
                    if (m_assetHandle.IsValid())
                    {
                        Addressables.Release(m_assetHandle);
                        m_assetHandle = default;
                    }
                    m_assetHandle = AssetRef.LoadAssetAsync();
                    await m_assetHandle.Task;
                    token.ThrowIfCancellationRequested();

                    if (m_assetHandle.Status != AsyncOperationStatus.Succeeded)
                        throw new Exception("Failed to load asset");

                    m_asset = m_assetHandle.Result;
                }

                var blockCount = Streaming ? Math.Min((int)k_slidingWindowSize, m_asset.BlockCount) : m_asset.BlockCount;
                // Drop the old m_blocks reference (any orphan LoadBlockAsync still writing
                // into it will harmlessly overwrite slots that nothing references anymore).
                m_blocks = null;
#if UNITY_EDITOR
                m_blocks = new Block[Application.isPlaying ? blockCount : 1];
#else
                m_blocks = new Block[blockCount];
#endif
                for (var i = 0; i < m_blocks.Length; i++)
                {
                    m_blocks[i].Handle = Addressables.LoadAssetAsync<DynGplatBlockAsset>(m_asset.Blocks[i]);
                    await m_blocks[i].Handle.Task;
                    token.ThrowIfCancellationRequested();
                    if (m_blocks[i].Handle.Status != AsyncOperationStatus.Succeeded)
                        throw new Exception($"Failed to load block {i}");
                    m_blocks[i].Asset = m_blocks[i].Handle.Result;
                }

                CreateResourcesForAsset();
                UpdateBuffers(true);
            }
            catch (OperationCanceledException)
            {
            }
        }

        async Task LoadBlockAsync()
        {
            // Load the next block ahead of the playhead. With k_slidingWindowSize=2
            // this gives us a 1-block lookahead.
            var targetBlockIndex = (CurrentBlockIndex + k_slidingWindowSize - 1) % m_asset.BlockCount;
            var index = (int)((m_slidingWindowIndex + 1) % k_slidingWindowSize);

            // Capture a fresh CTS scoped to this load so UnloadAsset can cancel it.
            var localCts = new CancellationTokenSource();
            m_blockLoadTokenSource = localCts;
            var token = localCts.Token;

            try
            {
                m_blocks[index].Asset = null;
                if (m_blocks[index].Handle.IsValid())
                {
                    Addressables.Release(m_blocks[index].Handle);
                    m_blocks[index].Handle = default;
                }

                token.ThrowIfCancellationRequested();

                var handle = Addressables.LoadAssetAsync<DynGplatBlockAsset>(m_asset.Blocks[targetBlockIndex]);

                await handle.Task;
                if (token.IsCancellationRequested)
                {
                    if (handle.IsValid())
                        Addressables.Release(handle);
                    token.ThrowIfCancellationRequested();
                }
                if (handle.Status != AsyncOperationStatus.Succeeded)
                    throw new Exception($"Failed to load block {targetBlockIndex}");

                // Guard against the renderer being torn down or asset swapped mid-flight.
                if (m_disposing || m_tokenSource == null || m_tokenSource.IsCancellationRequested)
                {
                    if (handle.IsValid())
                        Addressables.Release(handle);
                    return;
                }

                m_blocks[index].Asset = handle.Result;
                m_blocks[index].Handle = handle;
            }
            catch (OperationCanceledException)
            {
                // Swallow: cancellation is part of normal teardown/reload flow.
            }
            finally
            {
                if (ReferenceEquals(m_blockLoadTokenSource, localCts))
                    m_blockLoadTokenSource = null;
                localCts.Dispose();
            }
        }

        void LoadAssetSync()
        {
            m_asset = (DynGsplatAsset)AssetRef.Asset;
            if (!m_asset)
            {
                if (m_assetHandle.IsValid())
                {
                    Addressables.Release(m_assetHandle);
                    m_assetHandle = default;
                }
                m_assetHandle = AssetRef.LoadAssetAsync();
                m_assetHandle.WaitForCompletion();
                if (m_assetHandle.Status != AsyncOperationStatus.Succeeded)
                    throw new Exception("Failed to load asset");
                m_asset = m_assetHandle.Result;
            }

            CreateResourcesForAsset();
            var blockCount = Streaming ? Math.Min((int)k_slidingWindowSize, m_asset.BlockCount) : m_asset.BlockCount;
            m_blocks = null;
#if UNITY_EDITOR
            m_blocks = new Block[Application.isPlaying ? blockCount : 1];
#else
            m_blocks = new Block[blockCount];
#endif
            for (var i = 0; i < m_blocks.Length; i++)
            {
                m_blocks[i].Handle = Addressables.LoadAssetAsync<DynGplatBlockAsset>(m_asset.Blocks[i]);

                m_blocks[i].Handle.WaitForCompletion();
                if (m_blocks[i].Handle.Status != AsyncOperationStatus.Succeeded)
                    throw new Exception($"Failed to load block {i}");
                m_blocks[i].Asset = m_blocks[i].Handle.Result;
            }
        }

        void CreateResourcesForAsset()
        {
            if (!m_asset)
                return;

            m_renderer = new GsplatRendererImpl(m_asset.SplatCount, m_asset.SHBands);

            m_opacityBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, (int)m_asset.SplatCount,
                sizeof(float));
            m_residualIndex = new GraphicsBuffer(GraphicsBuffer.Target.Structured, (int)m_asset.ResidualIndexMaxSize,
                sizeof(uint));
            m_canonicalIndex = new GraphicsBuffer(GraphicsBuffer.Target.Structured, (int)m_asset.CanonicalIndexSize,
                sizeof(uint));
            m_codebookColor = new GraphicsBuffer(GraphicsBuffer.Target.Structured, (int)m_asset.CodebookRGBSize,
                sizeof(uint));
            m_codebookSH1 = new GraphicsBuffer(GraphicsBuffer.Target.Structured, (int)m_asset.CodebookSH1Size,
                sizeof(uint));
            m_codebookSH2 = new GraphicsBuffer(GraphicsBuffer.Target.Structured, (int)m_asset.CodebookSH2Size,
                sizeof(uint));
            m_codebookSH3 = new GraphicsBuffer(GraphicsBuffer.Target.Structured, (int)m_asset.CodebookSH3Size,
                sizeof(uint));
        }

        void DisposeResourcesForAsset()
        {
            DisposeSlowMotionBuffers();
            m_renderer?.Dispose();
            m_opacityBuffer?.Dispose();
            m_canonicalIndex?.Dispose();
            m_residualIndex?.Dispose();
            m_codebookColor?.Dispose();
            m_codebookSH1?.Dispose();
            m_codebookSH2?.Dispose();
            m_codebookSH3?.Dispose();

            m_renderer = null;
            m_opacityBuffer = null;
            m_canonicalIndex = null;
            m_residualIndex = null;
            m_codebookColor = null;
            m_codebookSH1 = null;
            m_codebookSH2 = null;
            m_codebookSH3 = null;
        }

        void LoadAsset()
        {
            if (AssetRef == null || !AssetRef.RuntimeKeyIsValid())
            {
                m_prevAssetGUID = "";
                return;
            }

            m_prevAssetGUID = AssetRef.AssetGUID;

#if UNITY_EDITOR
            var loadAsync = Application.isPlaying && AsyncLoading;
#else
            var loadAsync = AsyncLoading;
#endif
            if (loadAsync)
            {
                // Dispose any pre-existing CTS before allocating a new one.
                // Without this, repeated LoadAsset() calls (e.g. asset reference change in editor)
                // leak CancellationTokenSources.
                if (m_tokenSource != null)
                {
                    try { m_tokenSource.Cancel(); }
                    catch (ObjectDisposedException) { }
                    m_tokenSource.Dispose();
                    m_tokenSource = null;
                }
                m_tokenSource = new CancellationTokenSource();
                _ = LoadAssetAsync(m_tokenSource.Token);
            }
            else
                LoadAssetSync();

            m_currentTime = 0;
            CurrentFrame = 0;
            m_prevFrame = uint.MaxValue;
            m_slidingWindowIndex = k_slidingWindowSize - 1;
        }

        void UnloadAsset()
        {
            // Mark disposing first so any in-flight LoadBlockAsync that hasn't
            // observed cancellation yet will short-circuit instead of writing
            // back into a stale m_blocks array (which would leak Addressables handles).
            m_disposing = true;
            try
            {
                DisposeResourcesForAsset();

                if (m_tokenSource != null)
                {
                    m_tokenSource.Cancel();
                    m_tokenSource.Dispose();
                    m_tokenSource = null;
                }

                if (m_blockLoadTokenSource != null)
                {
                    try { m_blockLoadTokenSource.Cancel(); }
                    catch (ObjectDisposedException) { }
                    m_blockLoadTokenSource = null;
                }

                if (m_blocks != null)
                {
                    for (var i = 0; i < m_blocks.Length; i++)
                    {
                        var handle = m_blocks[i].Handle;
                        if (handle.IsValid())
                            Addressables.Release(handle);
                        m_blocks[i].Handle = default;
                        m_blocks[i].Asset = null;
                    }
                }

                if (m_assetHandle.IsValid())
                    Addressables.Release(m_assetHandle);
                m_assetHandle = default;
                m_asset = null;
            }
            finally
            {
                m_disposing = false;
            }
        }

        void OnEnable()
        {
            GsplatSorter.Instance.RegisterGsplat(this);

            m_kernelUpdateOpacity = ComputeShader.FindKernel("UpdateOpacity");
            m_kernelLoadBlockData = ComputeShader.FindKernel("LoadBlockData");
            m_kernelUpdateBlockData = ComputeShader.FindKernel("UpdateBlockData");

            m_audioSource = GetComponent<AudioSource>();
            m_audioSource.playOnAwake = false;
            // loop=false:音乐不在动画周期内自循环 —— 一个动画周期只播一遍,
            // 周期边界由 RewindOnAnimationLoop 重启。
            m_audioSource.loop = false;
            m_audioSource.spatialBlend = 0f;
            m_audioSource.volume = ResolveVolume();

            LoadAsset();
        }

        void OnDisable()
        {
            GsplatSorter.Instance.UnregisterGsplat(this);
            if (m_audioSource != null)
            {
                m_audioSource.Stop();
                m_audioSource = null;
            }
            UnloadAsset();
        }

        // -------- music sync --------

        bool ShouldPlayMusic()
        {
            if (m_audioSource == null || MusicClip == null || !PlayMusic)
                return false;
#if UNITY_EDITOR
            if (!Application.isPlaying)
                return false;
#endif
            return IsPlaying;
        }

        // 音乐"预滚"位置:负的 MusicStartOffset 表示让音乐早于动画开始,这里
        // 取绝对值作为 AudioSource.time 的起始偏移;正数则视为延迟,起始为 0。
        float GetMusicStartTime()
        {
            return Mathf.Max(0f, -MusicStartOffset);
        }

        // XR 头显落入 StageCollider 的世界 AABB → OnStageVolume,否则 OffStageVolume。
        // 任意一项未配置则视为常在台上(返回 OnStageVolume)。
        // 把 AABB 在 X/Y/Z 三个方向都向外扩展 StageEdgeMargin,站在舞台边缘外一小段
        // 仍判为'在台上',避免刚踩到边缘时音量掉到 OffStage。
        float ResolveVolume()
        {
            if (StageCollider == null || XrHeadTransform == null)
                return OnStageVolume;
            var b = StageCollider.bounds;
            var p = XrHeadTransform.position;
            float m = Mathf.Max(0f, StageEdgeMargin);
            bool onStage =
                p.x >= b.min.x - m && p.x <= b.max.x + m &&
                p.y >= b.min.y - m && p.y <= b.max.y + m &&
                p.z >= b.min.z - m && p.z <= b.max.z + m;
            return onStage ? OnStageVolume : OffStageVolume;
        }

        void SyncAudioClip()
        {
            if (m_audioSource.clip != MusicClip)
                m_audioSource.clip = MusicClip;
        }

        void StartMusicIfNeeded()
        {
            if (m_bulletTimePaused || !ShouldPlayMusic() || m_audioSource.isPlaying)
                return;
            // 正数 MusicStartOffset:动画先走 MusicStartOffset 秒,这段时间让音频保持静默。
            if (m_currentTime < MusicStartOffset)
                return;
            SyncAudioClip();
            m_audioSource.volume = ResolveVolume();
            m_audioSource.time = GetMusicStartTime();
            m_audioSource.Play();
        }

        // 动画循环时(检测 m_currentTime 是否回退)重启音乐。
        // - loop=false 时,AudioSource 不会自己循环,需要手动 Stop+Play;
        // - 音乐长于动画:Stop() 时音频自然截断在当前 time,新周期从起始位置重新开始。
        // - 音乐短于动画:可能这一周期音频已自然播完(isPlaying=false),不需 Stop,直接 Play 重启。
        void RewindOnAnimationLoop(float prevTime)
        {
            if (!ShouldPlayMusic() || m_currentTime >= prevTime)
                return;
            // 正数 offset 模式下,Stop 让 StartMusicIfNeeded 决定何时再启动(可能这一
            // 周期仍然在 delay 区间);否则直接 time=起播点,Play 已被 loop=false 拦住
            // 但 isPlaying=false,所以重新 Play()。
            if (m_audioSource.isPlaying)
            {
                if (MusicStartOffset > 0f)
                    m_audioSource.Stop();
                else
                {
                    m_audioSource.Stop();
                    m_audioSource.time = GetMusicStartTime();
                    m_audioSource.Play();
                }
            }
            else
            {
                // 音频已自然播完,等循环边界来重启
                SyncAudioClip();
                m_audioSource.volume = ResolveVolume();
                m_audioSource.time = GetMusicStartTime();
                m_audioSource.Play();
            }
        }

        void OnDestroy()
        {
            // Defensive cleanup: OnDisable usually runs before OnDestroy, but if Unity
            // tears the component down via DestroyImmediate in editor or domain reload
            // edge cases skip OnDisable, this guarantees resources are released.
            UnloadAsset();
        }

        void Update()
        {
            if (AssetRef.AssetGUID != m_prevAssetGUID)
            {
                UnloadAsset();
                LoadAsset();
            }

            if (!Valid || !GsplatSettings.Instance.Valid || !GsplatSorter.Instance.Valid)
                return;

            var prevTime = m_currentTime;

            // 同步音频状态:每帧把 MusicClip 推给 AudioSource(防止 Inspector 改了
            // MusicClip 没生效),按需启动 / 跟随动画循环重启。
            if (m_audioSource != null && MusicClip != null)
                SyncAudioClip();
            StartMusicIfNeeded();

            // 每帧根据 XR 头显位置刷新音量(在舞台上 OnStage,台下 OffStage)。
            if (m_audioSource != null)
                m_audioSource.volume = ResolveVolume();

#if UNITY_EDITOR
            if (Application.isPlaying && IsPlaying && !m_bulletTimePaused)
#else
            if (IsPlaying && !m_bulletTimePaused)
#endif
            {
                m_currentTime += Time.deltaTime * PlaybackRate;

                if (m_currentTime > m_asset.Duration)
                    m_currentTime -= m_asset.Duration;

                CurrentFrame = (uint)(m_currentTime * m_asset.FPS);
            }

            // 动画循环了(m_currentTime < prevTime),按"长截短等"规则重启音乐。
            RewindOnAnimationLoop(prevTime);

            if (CurrentFrame != m_prevFrame)
            {
                if (Streaming && CurrentLocalFrameIndex == 0)
                {
                    m_slidingWindowIndex = (m_slidingWindowIndex + 1) % k_slidingWindowSize;
                    _ = LoadBlockAsync();
                }

                if (CurrentBlock)
                {
                    var blockChanged = m_prevFrame / m_asset.BlockSize != CurrentBlockIndex;
                    m_prevFrame = CurrentFrame;
                    UpdateBuffers(blockChanged);
                }
                else
                {
                    CurrentFrame = m_prevFrame;
                    m_currentTime = prevTime;
                    // CurrentBlock is null (sliding-window swap just kicked off LoadBlockAsync
                    // which set m_blocks[index].Asset = null at line 161 while the new block is
                    // still loading async). Skip this update tick; next frame will retry once
                    // the new block has landed. Falling through to m_renderer.Render would
                    // NRE inside CurrentFrameAsset getter at line 68.
                    return;
                }
            }

            Bounds renderBounds=CurrentFrameAsset.Bounds;
            ApplySlowMotionBlend(ref renderBounds);
            m_renderer.Render(m_asset.SplatCount, transform, renderBounds, gameObject.layer, GammaToLinear);
        }

        void DisposeSlowMotionBuffers()
        {
            if(m_slowInputs!=null) foreach(var buffer in m_slowInputs) buffer?.Dispose();
            m_slowInputs=null; m_slowCount=0; m_slowFrame=uint.MaxValue; m_slowApplied=false;
            InterpolationAlpha=0;
            m_slowCheckedFrame=uint.MaxValue;m_slowCorrespondenceValid=false;
            UsedSafeFrameFallback=false;UnsafeTransitionCount=0;InterpolationCorrespondenceRms=0;
        }
        DynGsplatFrameAsset NextFrameForSlowMotion()
        {
            uint next=CurrentFrame+1;
            if(next>=m_asset.FrameCount)return null;
            uint block=next/m_asset.BlockSize;
            DynGplatBlockAsset asset;
            if(block==CurrentBlockIndex) asset=CurrentBlock;
            else {
#if UNITY_EDITOR
                bool streamed=Streaming && Application.isPlaying;
#else
                bool streamed=Streaming;
#endif
                int slot=streamed ? (int)((m_slidingWindowIndex+1)%k_slidingWindowSize) : (int)block;
                if(slot<0 || slot>=m_blocks.Length)return null;
                asset=m_blocks[slot].Asset;
            }
            int local=(int)(next%m_asset.BlockSize);
            return asset!=null && local<asset.Frames.Length ? asset.Frames[local] : null;
        }
        void UploadSlowFrame(DynGsplatFrameAsset a,DynGsplatFrameAsset b)
        {
            int count=a.Positions.Length;
            if(m_slowInputs==null || m_slowCount!=count) {
                DisposeSlowMotionBuffers(); m_slowCount=count;
                m_slowInputs=new GraphicsBuffer[8];
                int[] sizes={12,12,12,12,16,16,4,4};
                for(int i=0;i<8;i++)m_slowInputs[i]=new GraphicsBuffer(GraphicsBuffer.Target.Structured,count,sizes[i]);
            }
            if(m_slowFrame!=CurrentFrame) {
                m_slowInputs[0].SetData(a.Positions);m_slowInputs[1].SetData(b.Positions);
                m_slowInputs[2].SetData(a.Scales);m_slowInputs[3].SetData(b.Scales);
                m_slowInputs[4].SetData(a.Rotations);m_slowInputs[5].SetData(b.Rotations);
                m_slowInputs[6].SetData(a.Opacities);m_slowInputs[7].SetData(b.Opacities);
                m_slowFrame=CurrentFrame;
            }
        }
        void DispatchSlowFrame(float alpha)
        {
            int count=m_slowCount;
            int kernel=m_slowBlendShader.FindKernel("BlendFrameData");
            string[] names={"_PositionA","_PositionB","_ScaleA","_ScaleB","_RotationA","_RotationB","_OpacityA","_OpacityB"};
            for(int i=0;i<8;i++)m_slowBlendShader.SetBuffer(kernel,names[i],m_slowInputs[i]);
            m_slowBlendShader.SetBuffer(kernel,"_PositionOut",m_renderer.PositionBuffer);
            m_slowBlendShader.SetBuffer(kernel,"_ScaleOut",m_renderer.ScaleBuffer);
            m_slowBlendShader.SetBuffer(kernel,"_RotationOut",m_renderer.RotationBuffer);
            m_slowBlendShader.SetBuffer(kernel,"_ColorOut",m_renderer.ColorBuffer);
            InterpolationAlpha=Mathf.Clamp01(alpha);
            m_slowBlendShader.SetInt("_Count",count);m_slowBlendShader.SetFloat("_Blend",InterpolationAlpha);
            m_slowBlendShader.Dispatch(kernel,(count+255)/256,1,1);
        }
        public static bool CanInterpolateFrames(DynGsplatFrameAsset a,DynGsplatFrameAsset b,out float rms)
        {
            // Gaussian identities may be reordered between encoded blocks, even at equal counts.
            rms=float.PositiveInfinity;
            if(a==null || b==null || a.Positions==null || b.Positions==null || a.Positions.Length==0 || a.Positions.Length!=b.Positions.Length)return false;
            int count=a.Positions.Length,samples=Mathf.Min(1024,count),displaced=0;
            float diagonal=Mathf.Max(a.Bounds.size.magnitude,b.Bounds.size.magnitude);
            float threshold=Mathf.Max(.01f,diagonal*.04f),limit2=threshold*threshold;
            double squared=0;
            for(int j=0;j<samples;j++) {
                int i=(int)((long)j*count/samples);
                float d=(a.Positions[i]-b.Positions[i]).sqrMagnitude;
                if(float.IsNaN(d) || float.IsInfinity(d))return false;
                squared+=d;if(d>limit2)displaced++;
            }
            rms=(float)Math.Sqrt(squared/samples);
            return !(rms>threshold && displaced>samples*.2f);
        }
        bool HasContinuousPointCorrespondence(DynGsplatFrameAsset a,DynGsplatFrameAsset b)
        {
            if(m_slowCheckedFrame==CurrentFrame)return m_slowCorrespondenceValid;
            m_slowCheckedFrame=CurrentFrame;
            float rms;
            m_slowCorrespondenceValid=CanInterpolateFrames(a,b,out rms);
            InterpolationCorrespondenceRms=rms;
            if(!m_slowCorrespondenceValid)UnsafeTransitionCount++;
            return m_slowCorrespondenceValid;
        }
        void ApplySlowMotionBlend(ref Bounds renderBounds)
        {
            UsedSafeFrameFallback=false;
            // Compile and allocate during resource warmup, never on the first bullet-time frame.
            if(m_slowBlendShader!=null && m_slowInputs==null) {
                UploadSlowFrame(CurrentFrameAsset,CurrentFrameAsset);
                DispatchSlowFrame(0f);m_slowFrame=uint.MaxValue;
            }
            if(PlaybackRate>=.999f || m_slowBlendShader==null) {
                if(m_slowApplied) { UpdateBuffers(false); m_slowApplied=false; m_slowFrame=uint.MaxValue; }
                InterpolationAlpha=0; return;
            }
            var a=CurrentFrameAsset; var b=NextFrameForSlowMotion();
            int count=a.Positions.Length;
            if(b==null || b.Positions.Length!=count || b.Scales.Length!=count || b.Rotations.Length!=count || b.Opacities.Length!=count) {
                if(m_slowApplied)UpdateBuffers(false);
                m_slowApplied=false; m_slowFrame=uint.MaxValue; InterpolationAlpha=0; return;
            }
            if(!HasContinuousPointCorrespondence(a,b)) {
                // Keep the original valid frame until the next source frame. Its own decoded
                // color/SH data is then loaded normally, without any invalid cross-point morph.
                if(m_slowApplied)UpdateBuffers(false);
                m_slowApplied=false;InterpolationAlpha=0;UsedSafeFrameFallback=true;
                return;
            }
            if(m_slowFrame!=CurrentFrame)UploadSlowFrame(a,b);
            DispatchSlowFrame(m_currentTime*m_asset.FPS-CurrentFrame);
            renderBounds.Encapsulate(b.Bounds);m_slowApplied=true;
        }

        void UpdateBuffers(bool updateBlock)
        {
            m_renderer.PositionBuffer.SetData(CurrentFrameAsset.Positions);
            m_renderer.ScaleBuffer.SetData(CurrentFrameAsset.Scales);
            m_renderer.RotationBuffer.SetData(CurrentFrameAsset.Rotations);
            m_opacityBuffer.SetData(CurrentFrameAsset.Opacities);

            ComputeShader.SetInt(k_splatCount, (int)m_asset.SplatCount);
            ComputeShader.SetBuffer(m_kernelUpdateOpacity, k_opacityBuffer, m_opacityBuffer);
            ComputeShader.SetBuffer(m_kernelUpdateOpacity, k_colorBuffer, m_renderer.ColorBuffer);
            ComputeShader.Dispatch(m_kernelUpdateOpacity,
                (int)Math.Ceiling(m_asset.SplatCount / (float)k_groupSize), 1, 1);

            if (updateBlock)
            {
                m_residualIndex.SetData(CurrentBlock.ResidualIndex);
                m_canonicalIndex.SetData(CurrentBlock.CanonicalIndex);
                m_codebookColor.SetData(CurrentBlock.CodebookRGB);
                m_codebookSH1.SetData(CurrentBlock.CodebookSH1);
                m_codebookSH2.SetData(CurrentBlock.CodebookSH2);
                m_codebookSH3.SetData(CurrentBlock.CodebookSH3);

                ComputeShader.SetInt(k_splatCount, (int)m_asset.SplatCount);
                ComputeShader.SetBuffer(m_kernelLoadBlockData, k_canonicalIndex, m_canonicalIndex);
                ComputeShader.SetBuffer(m_kernelLoadBlockData, k_codebookColor, m_codebookColor);
                ComputeShader.SetBuffer(m_kernelLoadBlockData, k_codebookSH1, m_codebookSH1);
                ComputeShader.SetBuffer(m_kernelLoadBlockData, k_codebookSH2, m_codebookSH2);
                ComputeShader.SetBuffer(m_kernelLoadBlockData, k_codebookSH3, m_codebookSH3);
                ComputeShader.SetBuffer(m_kernelLoadBlockData, k_colorBuffer, m_renderer.ColorBuffer);
                ComputeShader.SetBuffer(m_kernelLoadBlockData, k_shBuffer, m_renderer.SHBuffer);
                ComputeShader.Dispatch(m_kernelLoadBlockData,
                    (int)Math.Ceiling(m_asset.SplatCount / (float)k_groupSize), 1, 1);
            }

            if (CurrentLocalFrameIndex == 0) return;
            ComputeShader.SetInt(k_localFrame, (int)CurrentLocalFrameIndex);
            ComputeShader.SetInt(k_blockSize, (int)m_asset.BlockSize);
            ComputeShader.SetBuffer(m_kernelUpdateBlockData, k_residualIndex, m_residualIndex);
            ComputeShader.SetBuffer(m_kernelUpdateBlockData, k_codebookColor, m_codebookColor);
            ComputeShader.SetBuffer(m_kernelUpdateBlockData, k_codebookSH1, m_codebookSH1);
            ComputeShader.SetBuffer(m_kernelUpdateBlockData, k_codebookSH2, m_codebookSH2);
            ComputeShader.SetBuffer(m_kernelUpdateBlockData, k_codebookSH3, m_codebookSH3);
            ComputeShader.SetBuffer(m_kernelUpdateBlockData, k_colorBuffer, m_renderer.ColorBuffer);
            ComputeShader.SetBuffer(m_kernelUpdateBlockData, k_shBuffer, m_renderer.SHBuffer);
            const int groupSizeX = k_groupSize / 4;
            ComputeShader.Dispatch(m_kernelUpdateBlockData,
                ((int)m_asset.SplatCount + groupSizeX - 1) / groupSizeX, 1, 1);
        }
    }
}
