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

using Xunit;

namespace GS.TestHarness.Tests;

public sealed class LoadSlotTests
{
    [Fact]
    public void The_control_client_and_the_first_client_take_the_first_slot_and_the_rest_take_turns()
    {
        int[] slots = [1, 2, 3];
        Assert.Equal(1, LoadRun.SlotFor(slots, 0)); // the control client's number is 0
        Assert.Equal([1, 2, 3, 1, 2], Enumerable.Range(1, 5).Select(n => LoadRun.SlotFor(slots, n)));
    }
}
