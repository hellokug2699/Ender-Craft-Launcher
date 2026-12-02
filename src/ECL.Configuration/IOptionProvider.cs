// SPDX-License-Identifier: GPL-3.0-only

namespace Ecl.Configuration;

public interface IOptionProvider
{
    IEnumerable<OptionDefinition> GetOptions();
}
