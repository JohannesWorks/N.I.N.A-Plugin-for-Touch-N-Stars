using System;
using System.ComponentModel;

namespace TouchNStars.Server.V3.Core;

/// <summary>
/// Reports changes of one property of an object that may be replaced by another one, e.g. the connected guider.
/// </summary>
internal sealed class PropertyWatch(string property, Action changed)
{
    private INotifyPropertyChanged target;

    /// <summary>Watches this object instead of the previous one; null ends it. Not for several threads at once.</summary>
    public void Follow(INotifyPropertyChanged next)
    {
        if (ReferenceEquals(next, target)) return;
        if (target != null) target.PropertyChanged -= OnPropertyChanged;
        target = next;
        if (target != null) target.PropertyChanged += OnPropertyChanged;
    }

    private void OnPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        // An empty name means that everything may have changed
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == property) changed();
    }
}
