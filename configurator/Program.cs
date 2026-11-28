// SPDX-License-Identifier: GPL-3.0-only

namespace WicanJ2534Configurator;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}
