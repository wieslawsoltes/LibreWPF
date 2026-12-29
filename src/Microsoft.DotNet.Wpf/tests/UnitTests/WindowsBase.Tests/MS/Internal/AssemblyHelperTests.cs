// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;

namespace MS.Internal.Tests;

public class AssemblyHelperTests
{
    // Data binding asks for the extension at every value it reads. The file is not beside these tests.
    [Fact]
    public void ExtensionsForSystemXml_MissingExtension_IsLoadedOnlyOnce()
    {
        int attempts = 0;
        ResolveEventHandler count = (_, args) =>
        {
            if (args.Name.StartsWith("PresentationFramework-SystemXml,", StringComparison.Ordinal))
            {
                attempts++;
            }

            return null;
        };

        AppDomain.CurrentDomain.AssemblyResolve += count;
        try
        {
            for (int i = 0; i < 100; i++)
            {
                AssemblyHelper.ExtensionsForSystemXml(force: true).Should().BeNull();
            }
        }
        finally
        {
            AppDomain.CurrentDomain.AssemblyResolve -= count;
        }

        attempts.Should().BeLessThanOrEqualTo(1);
    }
}
