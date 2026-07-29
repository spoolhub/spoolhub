using System.IO.Compression;
using System.Text;
using Application.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Test;

public class GcodeParserServiceTests
{
    private readonly GcodeParserService _sut = new(NullLogger<GcodeParserService>.Instance);

    [Fact]
    public void ParseSliceInfoFilamentUsage_MapsFilamentsViaAmsMapping()
    {
        var xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <config>
              <plate>
                <metadata key="weight" value="162.00"/>
                <filament id="1" tray_info_idx="GFA00" type="PLA" color="#000000" used_m="4.00" used_g="12.00"/>
                <filament id="2" tray_info_idx="GFA00" type="PLA" color="#888888" used_m="50.00" used_g="150.00"/>
              </plate>
            </config>
            """;
        var bytes = BuildThreeMfWithSliceInfo(xml);

        // Filament 1 → tray 0, filament 2 → tray 3 (same as HA ams_mapping).
        var usage = _sut.ParseSliceInfoFilamentUsage(bytes, [0, 3]);

        Assert.NotNull(usage);
        Assert.Equal(162f, usage!.PlateWeightG);
        Assert.Equal(12f, usage.TrayGramsByIndex[0]);
        Assert.Equal(150f, usage.TrayGramsByIndex[3]);
    }

    [Fact]
    public void ParseSliceInfoFilamentUsage_WhenMappingMissing_ReturnsNoTrayGrams()
    {
        var xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <config>
              <plate>
                <metadata key="weight" value="13.26"/>
                <filament id="1" used_m="4.2" used_g="13.26"/>
              </plate>
            </config>
            """;
        var bytes = BuildThreeMfWithSliceInfo(xml);

        var usage = _sut.ParseSliceInfoFilamentUsage(bytes, Array.Empty<int>());

        Assert.NotNull(usage);
        Assert.Equal(13.26f, usage!.PlateWeightG);
        Assert.Empty(usage.TrayGramsByIndex);
    }

    private static byte[] BuildThreeMfWithSliceInfo(string sliceInfoXml)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("Metadata/slice_info.config");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(sliceInfoXml);
        }

        return ms.ToArray();
    }
}
