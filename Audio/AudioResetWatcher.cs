using System;
using System.Threading;
using UnityEngine;

namespace AyaHitmarker.Audio;

/// <summary>
/// 监听音频引擎重置。
///
/// <para>
/// 1.3.5.1 的游戏会在运行中重建整个音频引擎：<c>EFT.AudioUtils.ResetAudioBuffer</c>
/// （启动 / 进局流程 / 返回主菜单 / Meta XR 出错后的自动恢复）以及玩家插拔耳机、切换输出设备。
/// 游戏给自己的声源加了 <c>IAudioEngineResetListener</c> 恢复逻辑，插件必须自己处理：
/// <c>AudioClip.Create</c> 出来的 clip 没有磁盘资源可供引擎重新加载。
/// </para>
///
/// 回调里只置位；重建 clip 与声源由 <c>AyaBehaviour</c> 在主线程完成。
/// </summary>
internal sealed class AudioResetWatcher
{
    private int _resets;

    // 必须持有强引用，并用同一个委托对象退订，否则热重载后旧代次仍会收到回调。
    private AudioSettings.AudioConfigurationChangeHandler? _handler;

    internal void Subscribe()
    {
        if (_handler != null) return;
#if SPT_MONO
        AudioSettings.AudioConfigurationChangeHandler handler = OnChanged;
        AudioSettings.OnAudioConfigurationChanged += handler;
#else
        // interop 的 event 每次 += / -= 都会新建一个 IL2CPP 委托，退订时对不上；直接走原生访问器。
        AudioSettings.AudioConfigurationChangeHandler handler = (Action<bool>)OnChanged;
        AudioSettings.add_OnAudioConfigurationChanged(handler);
#endif
        _handler = handler;
    }

    internal void Unsubscribe()
    {
        var handler = _handler;
        if (handler == null) return;
        _handler = null;
#if SPT_MONO
        AudioSettings.OnAudioConfigurationChanged -= handler;
#else
        AudioSettings.remove_OnAudioConfigurationChanged(handler);
#endif
    }

    /// <summary>取走自上次调用以来的重置次数（主线程每帧调用）。</summary>
    internal int TakeResets() => Interlocked.Exchange(ref _resets, 0);

    private void OnChanged(bool deviceWasChanged) => Interlocked.Increment(ref _resets);
}
