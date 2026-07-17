using PixelWatch.Native;

namespace PixelWatch.Services;

/// <summary>
/// 감시가 진행되는 동안 시스템 절전(Sleep)과 디스플레이 꺼짐을 막는다.
/// SetThreadExecutionState의 ES_CONTINUOUS 상태는 Reset()이 호출될 때까지 유지된다.
///
/// 주의: 사용자가 직접 하는 재부팅/종료나 관리자 정책에 의한 강제 재시작까지
/// 막을 수는 없다(OS 권한 밖). 이 서비스는 "자동 절전/화면보호기/디스플레이 꺼짐"을
/// 방지한다.
/// </summary>
public sealed class KeepAwakeService
{
    private bool _active;
    private readonly object _lock = new();

    /// <summary>절전·화면 꺼짐 방지를 켠다.</summary>
    public void Prevent()
    {
        lock (_lock)
        {
            NativeMethods.SetThreadExecutionState(
                NativeMethods.EXECUTION_STATE.ES_CONTINUOUS
                | NativeMethods.EXECUTION_STATE.ES_SYSTEM_REQUIRED
                | NativeMethods.EXECUTION_STATE.ES_DISPLAY_REQUIRED);
            _active = true;
        }
    }

    /// <summary>정상 전원 관리 상태로 되돌린다.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            if (!_active) return;
            NativeMethods.SetThreadExecutionState(NativeMethods.EXECUTION_STATE.ES_CONTINUOUS);
            _active = false;
        }
    }

    public bool IsActive
    {
        get { lock (_lock) return _active; }
    }
}
