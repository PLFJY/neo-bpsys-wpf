using System;
using System.IO;
using System.Text;
using neo_bpsys_wpf.Services;
using Xunit;

namespace neo_bpsys_wpf.Tests.Services;

/// <summary>验证应用更新所用的固定发布者公钥和 Release 资产清单格式。</summary>
public sealed class ReleaseAssetSignatureServiceTest
{
    private const string Tag = "v3.2.6+test123";
    private const string Signature = "Utg4WU3hmObKD+fBsROFMb2lK7NlIG9q5WtTQV16uUc4OUOspOYw7BfNn1ywW4fUYDiggHvD4B5BkAa5xj+Tsg==";

    private const string Manifest = "{\"SchemaVersion\":1,\"Tag\":\"v3.2.6+test123\",\"ProductVersion\":\"v3.2.6+test123\",\"SourceCommit\":\"0123456789abcdef0123456789abcdef01234567\",\"BuildMeta\":\"0123456\",\"ModuleVersion\":\"26.12.6\",\"RuntimeAbiVersion\":1,\"SmartBpInputSha256\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"Assets\":[{\"Name\":\"neo-bpsys-wpf_Installer.exe\",\"Size\":123,\"Sha256\":\"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\"}]}";

    /// <summary>验证使用仓库固定公钥签名的发布清单可离线验证并读取安装包摘要。</summary>
    [Fact]
    public void Verify_AcceptsPublisherSignedManifestForExactTag()
    {
        var manifest = ReleaseAssetSignatureService.Verify(Encoding.UTF8.GetBytes(Manifest), Signature, Tag);

        Assert.Equal(Tag, manifest.Tag);
        Assert.Equal("neo-bpsys-wpf_Installer.exe", ReleaseAssetSignatureService.RequireAsset(manifest, "neo-bpsys-wpf_Installer.exe").Name);
        Assert.Equal(123, ReleaseAssetSignatureService.RequireAsset(manifest, "neo-bpsys-wpf_Installer.exe").Size);
    }

    /// <summary>验证签名内容被更改或 Release tag 不符时不会接受已签名的安装包摘要。</summary>
    [Fact]
    public void Verify_RejectsTamperedContentAndUnexpectedTag()
    {
        var changed = Encoding.UTF8.GetBytes(Manifest.Replace("\"Size\":123", "\"Size\":124", StringComparison.Ordinal));

        Assert.Throws<InvalidDataException>(() => ReleaseAssetSignatureService.Verify(changed, Signature, Tag));
        Assert.Throws<InvalidDataException>(() => ReleaseAssetSignatureService.Verify(Encoding.UTF8.GetBytes(Manifest), Signature, "v3.2.7+test123"));
    }
}
