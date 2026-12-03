/* Copyright(C) 2026  Rob Morgan (robert.morgan.e@gmail.com)

    This program is free software: you can redistribute it and/or modify
    it under the terms of the GNU General Public License as published
    by the Free Software Foundation, either version 3 of the License, or
    (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */

using System.Collections;
using System.Reflection;
using System.Runtime.ExceptionServices;
using ASCOM.Common.DeviceInterfaces;

namespace GS.TestHarness.Engine;

/// <summary>
/// Stands between a check and the mount, noting the last ITelescopeV4 member called and its arguments
/// ("SlewToCoordinatesAsync(25, 45)", "Tracking = False"), so a call that loses the device can be named.
/// </summary>
public class CallRecorder : DispatchProxy
{
    private ITelescopeV4 _telescope = null!;
    private Action<string> _note = null!;

    public static ITelescopeV4 Wrap(ITelescopeV4 telescope, Action<string> note)
    {
        var proxy = Create<ITelescopeV4, CallRecorder>();
        var recorder = (CallRecorder)(object)proxy;
        recorder._telescope = telescope;
        recorder._note = note;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        _note(Describe(targetMethod!, args ?? []));
        try
        {
            return targetMethod!.Invoke(_telescope, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            // The check must see the driver's own exception, as without the recorder.
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static string Describe(MethodInfo method, object?[] args)
    {
        static string Value(object? v) => v is string or not IEnumerable ? CheckContext.Show(v) : "…";
        if (method.IsSpecialName && method.Name.StartsWith("get_", StringComparison.Ordinal)) return method.Name[4..];
        if (method.IsSpecialName && method.Name.StartsWith("set_", StringComparison.Ordinal)) return $"{method.Name[4..]} = {Value(args[0])}";
        return $"{method.Name}({string.Join(", ", args.Select(Value))})";
    }
}
