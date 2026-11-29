using PCL.Core.App.Region;

namespace PCL.UI.Bridges;

/// <summary>
/// 区域限制功能桥接。
/// 本机构建已去掉中国大陆下载限制，恒定放行。
/// </summary>
public sealed class RestrictedFeaturesBridge : IRestrictedFeatures
{
    public bool IsRestricted => false;

    public bool Check(string feature) => true;

    public void ThrowIfRestricted(string feature)
    {
        // 恒定放行，不抛取消异常
    }

    // 保留评估入口供调试，但不再用于拦截
    private static RegionAssessment _Assess()
    {
        return new RegionAssessment(RegionClassification.Other, "local-unrestricted-build");
    }
}
