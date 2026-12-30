using CommunityToolkit.Mvvm.ComponentModel;
using SqlDbTransfer.Core.Schema;

namespace SqlDbTransfer.Wpf.ViewModels;

public sealed partial class TableItem(TableInfo info) : ObservableObject
{
    public string Name { get; } = info.Name;
    public string Rows { get; } = $"{(info.IsEstimate ? "~" : "")}{info.RowCount:N0}";

    [ObservableProperty]
    public partial bool IsSelected { get; set; } = true;
}
