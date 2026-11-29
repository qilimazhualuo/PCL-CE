using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.App.Region;

namespace PCL.Core.Test;

[TestClass]
public class RegionPolicyTest
{
    [TestMethod]
    public void AlwaysUnrestrictedForLocalBuild()
    {
        var china = RegionPolicy.Evaluate(Signals("CN", "China Standard Time"));
        Assert.AreEqual(RegionClassification.Other, china.Classification);
        Assert.IsFalse(china.IsRestricted);

        var missing = RegionPolicy.Evaluate(new RegionSignals(null, false, null, false));
        Assert.AreEqual(RegionClassification.Other, missing.Classification);
        Assert.IsFalse(missing.IsRestricted);
    }

    private static RegionSignals Signals(string? geo, string? timeZone) =>
        new(geo, true, timeZone, true);
}
