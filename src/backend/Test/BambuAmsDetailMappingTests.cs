using System.Text.Json;
using Application.Services;

namespace Test;

public class BambuAmsDetailMappingTests
{
    [Fact]
    public void ParseTrayGrams_ZeroBasedIndexes_MapsDirectly()
    {
        using var doc = JsonDocument.Parse("""
            {
              "amsDetailMapping": [
                { "ams": 0, "weight": 12.5 },
                { "ams": 3, "weight": 150.0 }
              ]
            }
            """);

        var trays = BambuAmsDetailMapping.ParseTrayGrams(doc.RootElement);
        Assert.Equal(12.5f, trays[0]);
        Assert.Equal(150f, trays[3]);
    }

    [Fact]
    public void ParseTrayGrams_OneBasedIndexes_ConvertsToZeroBased()
    {
        // Cloud sometimes sends AMS Lite UI tray numbers 1–4 instead of 0–3.
        using var doc = JsonDocument.Parse("""
            {
              "amsDetailMapping": [
                { "ams": 1, "weight": 12.5 },
                { "ams": 4, "weight": 150.0 }
              ]
            }
            """);

        var trays = BambuAmsDetailMapping.ParseTrayGrams(doc.RootElement);
        Assert.Equal(12.5f, trays[0]);
        Assert.Equal(150f, trays[3]);
        Assert.False(trays.ContainsKey(1));
    }

    [Fact]
    public void ParseTrayGrams_StringAmsAndWeight_Parses()
    {
        using var doc = JsonDocument.Parse("""
            {
              "amsDetailMapping": [
                { "ams": "0", "weight": "8.25" },
                { "ams": "3", "weight": "40" }
              ]
            }
            """);

        var trays = BambuAmsDetailMapping.ParseTrayGrams(doc.RootElement);
        Assert.Equal(8.25f, trays[0]);
        Assert.Equal(40f, trays[3]);
    }

    [Fact]
    public void ParseTrayGrams_HaSampleAms4_MapsToTray4WhenOneBased()
    {
        using var doc = JsonDocument.Parse("""
            {
              "amsDetailMapping": [
                { "ams": 4, "weight": 34.62 }
              ]
            }
            """);

        var trays = BambuAmsDetailMapping.ParseTrayGrams(doc.RootElement);
        Assert.Equal(34.62f, trays[3]);
    }

    [Fact]
    public void ParseTrayGrams_ExternalAms254_MapsToExtra()
    {
        using var doc = JsonDocument.Parse("""
            {
              "amsDetailMapping": [
                { "ams": 0, "weight": 12.5 },
                { "ams": 254, "weight": 8.0 }
              ]
            }
            """);

        var trays = BambuAmsDetailMapping.ParseTrayGrams(doc.RootElement);
        Assert.Equal(12.5f, trays[0]);
        Assert.Equal(8f, trays[254]);
    }
}

public class ProfileLabelTests
{
    [Theory]
    [InlineData("0.2mm layer, 2 walls, 15% infill", true)]
    [InlineData("0.2mm 层高, 2 层墙, 10% 填充-", true)]
    [InlineData("_Superseded_ v0.3 - 2-Tone 3 Wall", false)]
    [InlineData("model.gcode.3mf", false)]
    public void IsProfileLabel_DetectsSlicerProfiles(string name, bool expected)
    {
        Assert.Equal(expected, MqttMessageProcessor.IsProfileLabel(name));
    }
}
