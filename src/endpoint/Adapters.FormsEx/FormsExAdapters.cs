using System;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Forms;
using Unison.Endpoint.WinForms;
using Unison.Protocol;

namespace Unison.Adapters.FormsEx;

/// <summary>Capabilities for FormsEx controls whose value differs from their standard WinForms base class.</summary>
public static class FormsExAdapters
{
    /// <summary>Registers the adapters for FormsEx's controls.</summary>
    public static void Register(AdapterRegistry adapters)
    {
        // Bind to properties exposed by the application, without shipping a control library.
        adapters.Add<Control>(control =>
        {
            for (Type? type = control.GetType(); type != null; type = type.BaseType)
            {
                switch (type.Name)
                {
                    case "NumericUpDownEx":
                    case "TrackBarEx":
                        var properties = TypeDescriptor.GetProperties(control);
                        if (properties["Value"] is not { IsReadOnly: false } value || value.PropertyType != typeof(decimal)
                            || properties["Minimum"] is not { } minimum || minimum.PropertyType != typeof(decimal)
                            || properties["Maximum"] is not { } maximum || maximum.PropertyType != typeof(decimal))
                            return null;
                        return new DecimalRange(control, () => (decimal)value.GetValue(control)!,
                            number => value.SetValue(control, number), () => (decimal)minimum.GetValue(control)!,
                            () => (decimal)maximum.GetValue(control)!);
                    case "DateTimePickerEx" when control is DateTimePicker picker:
                        return new DatePicker(picker);
                    case "DirectoryPathLabel" when TypeDescriptor.GetProperties(control)["Directory"] is { } directory:
                        return new DirectoryLabel(control, directory);
                }
            }
            return null;
        });
    }

    private sealed class DecimalRange(
        Control control,
        Func<decimal> current,
        Action<decimal> set,
        Func<decimal> minimum,
        Func<decimal> maximum
    ) : IValue, IRange
    {
        public double Minimum => (double)minimum();
        public double Maximum => (double)maximum();
        public double Value => (double)current();
        string IValue.Value => current().ToString(CultureInfo.InvariantCulture);
        public bool IsReadOnly => !control.Enabled;

        public void SetValue(string value)
        {
            if (!decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number))
                throw new AutomationException(ErrorCodes.BadArgument, $"Expected a numeric value for {control.Name}.");
            SetValue(number);
        }

        public void SetValue(double value)
        {
            if (double.IsNaN(value))
                throw new AutomationException(ErrorCodes.BadArgument, $"Expected a numeric value for {control.Name}.");
            SetValue((decimal)Math.Max(Minimum, Math.Min(Maximum, value)));
        }

        private void SetValue(decimal value) => set(Math.Max(minimum(), Math.Min(maximum(), value)));
    }

    private sealed class DatePicker(DateTimePicker control) : IValue, IToggle
    {
        public string Value => control.Value.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
        public bool IsReadOnly => !control.Enabled;
        public bool? IsChecked => control.ShowCheckBox ? control.Checked : null;

        public void SetValue(string value)
        {
            if (!DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out DateTime date))
                throw new AutomationException(ErrorCodes.BadArgument, $"Expected a date and time for {control.Name}.");
            control.Value = date;
        }

        public void SetChecked(bool value)
        {
            if (IsChecked is null)
                throw new AutomationException(ErrorCodes.NotSupported, $"{control.Name} has no checkbox.");
            control.Checked = value;
        }
    }

    private sealed class DirectoryLabel(Control control, PropertyDescriptor directory) : IValue
    {
        public string Value => directory.GetValue(control) as string ?? "";
        public bool IsReadOnly => true;

        public void SetValue(string value) =>
            throw new AutomationException(ErrorCodes.NotSupported, $"{control.Name} only displays the current directory.");
    }
}
