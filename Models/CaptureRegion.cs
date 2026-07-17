namespace PixelWatch.Models;

/// <summary>
/// 감시 대상 화면 영역. 모든 값은 가상 화면 기준의 "물리 픽셀" 좌표.
/// </summary>
public readonly record struct CaptureRegion(int X, int Y, int Width, int Height)
{
    public bool IsValid => Width > 0 && Height > 0;

    public override string ToString() => IsValid
        ? $"X:{X}  Y:{Y}  W:{Width}  H:{Height}"
        : "(미지정)";
}
