using OnlyWinget.Application.Winget;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace OnlyWinget.Application.Presentation;

public sealed class SourceRow : INotifyPropertyChanged
{
    private string name;
    private string argument;
    private string type;
    private string status;
    private bool isEnabled;

    public SourceRow(string name, string argument, string type, string status, bool isEnabled)
    {
        this.name = name;
        this.argument = argument;
        this.type = type;
        this.status = status;
        this.isEnabled = isEnabled;
    }

    public string Name
    {
        get => name;
        set => SetProperty(ref name, value);
    }

    public string Argument
    {
        get => argument;
        set => SetProperty(ref argument, value);
    }

    public bool CanRemove => !WingetSource.IsDefaultName(name);

    public string Type
    {
        get => type;
        set => SetProperty(ref type, value);
    }

    public string Status
    {
        get => status;
        set => SetProperty(ref status, value);
    }

    public bool IsEnabled
    {
        get => isEnabled;
        set => SetProperty(ref isEnabled, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetProperty<T>(ref T storage, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(storage, value)) return;
        storage = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    public override bool Equals(object? obj) =>
        obj is SourceRow other &&
        name == other.name &&
        argument == other.argument &&
        type == other.type &&
        status == other.status &&
        isEnabled == other.isEnabled;

    public override int GetHashCode() =>
        global::System.HashCode.Combine(name, argument, type, status, isEnabled);

    // WinUI takes the accessible name of a list item from ToString().
    public override string ToString() => name;
}
