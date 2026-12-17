using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace OConnect.Wpf.Views;

/// <summary>
/// 带整批替换/追加的 ObservableCollection：批量操作期间压掉逐条 CollectionChanged，
/// 结束后只发一次 Reset。
///
/// <para>为什么需要：ListCollectionView 收到每条 Add 都会立刻带排序/过滤重算一次视图。
/// 文件页原来 Clear + 逐条 Add，152 条就是 153 次全量重排，切目录的卡顿主要在这；
/// Reset 只触发一次整批刷新。另一个坑：<c>DeferRefresh</c> 期间改源集合会抛
/// 「延迟 Refresh 时无法更改 CollectionView」——批量改集合根本不该套 DeferRefresh。</para>
///
/// <para>和 ObservableCollection 本身一样只允许 UI 线程调用。直接写受保护的 Items
/// 绕过逐条通知；结束后补 Count/Item[] 的 PropertyChanged，绑定不留旧值。</para>
/// </summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    private bool _suppress;

    /// <summary>整批替换：一次 Reset，代替 Clear + N 次 Add 的 N+1 次刷新。</summary>
    public void ReplaceAll(IEnumerable<T> items)
    {
        _suppress = true;
        try
        {
            Items.Clear();
            foreach (var item in items)
            {
                Items.Add(item);
            }
        }
        finally
        {
            _suppress = false;
        }

        RaiseBulkChanged();
    }

    /// <summary>整批追加：一次 Reset。分页补页用，不再套 DeferRefresh。</summary>
    public void AddRange(IEnumerable<T> items)
    {
        _suppress = true;
        try
        {
            foreach (var item in items)
            {
                Items.Add(item);
            }
        }
        finally
        {
            _suppress = false;
        }

        RaiseBulkChanged();
    }

    protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
    {
        if (_suppress)
        {
            return;
        }

        base.OnCollectionChanged(e);
    }

    private void RaiseBulkChanged()
    {
        OnPropertyChanged(new PropertyChangedEventArgs("Count"));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}