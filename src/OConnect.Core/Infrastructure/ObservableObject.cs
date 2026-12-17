using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace OConnect.Core.Infrastructure;

/// <summary>
/// 最小可用的 MVVM 基类（不依赖 CommunityToolkit，减少 NuGet 依赖）。
/// </summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    /// <summary>设置字段并在值变化时通知；返回是否发生变化。</summary>
    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    /// <summary>批量通知（用于“一个操作影响多个计算属性”的场景）。</summary>
    protected void RaiseAll()
    {
        OnPropertyChanged(string.Empty);
    }
}
