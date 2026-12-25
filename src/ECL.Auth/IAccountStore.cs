// SPDX-License-Identifier: GPL-3.0-only

namespace Ecl.Auth;

public interface IAccountStore
{
    AccountsDocument Load();

    void Save(AccountsDocument document);
}
