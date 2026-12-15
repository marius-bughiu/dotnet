// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.AspNetCore.Testing;
using Microsoft.DotNet.RemoteExecutor;

namespace Microsoft.AspNetCore.Identity.Test;

public class UpperInvariantLookupNormalizerTest
{
    [ConditionalTheory]
    [RemoteExecutionSupported]
    [InlineData("unset", "composed")]
    [InlineData("unset", "decomposed")]
    [InlineData("false", "composed")]
    [InlineData("false", "decomposed")]
    [InlineData("true", "composed")]
    [InlineData("true", "decomposed")]
    public void NormalizationCompatibilityOptionAppliesToNamesAndEmails(string setting, string form)
    {
        var options = new RemoteInvokeOptions();
        if (setting != "unset")
        {
            options.RuntimeConfigurationOptions.Add("Microsoft.AspNetCore.Identity.InsecureAllowArbitraryLengthNormalization", setting);
        }

        using var remote = RemoteExecutor.Invoke(static (expectedSetting, sourceForm) =>
        {
            var normalizer = new UpperInvariantLookupNormalizer();
            var prefixLength = sourceForm == "composed" ? 256 : 255;
            var suffix = sourceForm == "composed" ? "é" : "e\u0301";
            var name = new string('a', prefixLength) + suffix;
            Assert.Equal(257, name.Length);
            if (expectedSetting == "true")
            {
                var expected = new string('A', prefixLength) + "É";
                Assert.Equal(expected, normalizer.NormalizeName(name));
                Assert.Equal(expected, normalizer.NormalizeEmail(name));
            }
            else
            {
                Assert.Throws<InvalidOperationException>(() => normalizer.NormalizeName(name));
                Assert.Throws<InvalidOperationException>(() => normalizer.NormalizeEmail(name));
            }
        }, setting, form, options);
    }

    [Fact]
    public void NormalizesNamesAtTheDefaultUnicodeLengthLimit()
    {
        var normalizer = new UpperInvariantLookupNormalizer();
        var name = new string('a', 254) + "e\u0301";
        var expected = new string('A', 254) + "É";
        Assert.Equal(expected, normalizer.NormalizeName(name));
        Assert.Equal(expected, normalizer.NormalizeEmail(name));
        Assert.Throws<InvalidOperationException>(() => normalizer.NormalizeName(name + "a"));
        Assert.Throws<InvalidOperationException>(() => normalizer.NormalizeEmail(name + "a"));
        Assert.Equal(new string('A', 257), normalizer.NormalizeEmail(new string('a', 257)));
    }
}
