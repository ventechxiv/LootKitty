using LootKitty.Core.Queue;
using LootKitty.Core.Treasure;

namespace LootKitty.Core.Tests;

public class MapCoordinateTests
{
    // Expected values were produced by Dalamud.Utility.MapUtil.ConvertWorldCoordXZToMapCoord on 2026-12-06.
    [Theory]
    [InlineData(0f, 100u, 0, 21.48f)]
    [InlineData(1024f, 100u, 0, 41.96f)]
    [InlineData(-1024f, 100u, 0, 1f)]
    [InlineData(295.983f, 100u, 0, 27.39966f)]
    [InlineData(100f, 200u, 0, 13.24f)]
    [InlineData(512f, 200u, 0, 21.48f)]
    [InlineData(-34.14f, 95u, -50, 20.875095f)]
    [InlineData(250f, 400u, 100, 13.12f)]
    public void WorldToMapMatchesDalamud(float world, uint size, int offset, float expected)
    {
        Assert.Equal(expected, MapCoordinates.WorldToMap(world, size, offset), 3);
    }

    [Theory]
    [InlineData(123.4f, 100u, 0)]
    [InlineData(-500f, 200u, -30)]
    [InlineData(42f, 95u, 12)]
    public void MapToWorldInvertsWorldToMap(float world, uint size, int offset)
    {
        var map = MapCoordinates.WorldToMap(world, size, offset);
        Assert.Equal(world, MapCoordinates.MapToWorld(map, size, offset), 2);
    }

    [Fact]
    public void ZeroSizeFactorFallsBackTo100()
    {
        Assert.Equal(MapCoordinates.WorldToMap(10, 100, 0), MapCoordinates.WorldToMap(10, 0, 0));
    }

    [Fact]
    public void PlausibilityRejectsOutOfRangeManualCoordinates()
    {
        Assert.True(MapCoordinates.IsPlausibleMapCoordinate(24.3f));
        Assert.False(MapCoordinates.IsPlausibleMapCoordinate(0.5f));
        Assert.False(MapCoordinates.IsPlausibleMapCoordinate(243f));
    }
}

public class TreasureMapWindowTests
{
    // Real Western La Noscea data: Map 18 "s1f4/00", size 100, offset 0; Leather (rank 1) spots 21/22/23.
    private static TreasureCatalog WesternLaNoscea(int offsetX = 0, int offsetY = 0) => new(
        [new TreasureRank(1, "Timeworn Leather Map", 6688, 2001087, "Leather Treasure Map", 1, false)],
        [
            new TreasureSpot(1, 21, 138, 18, "Western La Noscea", 639, 0, 333, 34.3f, 28.1f),
            new TreasureSpot(1, 22, 138, 18, "Western La Noscea", 160, 0, 106, 24.7f, 23.6f),
            new TreasureSpot(1, 23, 138, 18, "Western La Noscea", 451, 0, 277, 30.5f, 27.0f),
        ],
        maps: [new MapInfo(18, 138, "s1f4/00", 100, offsetX, offsetY)]);

    [Fact]
    public void RealInGameReadingResolvesToSpot22()
    {
        // Observed in game 2026-12-06 with the TreasureMap window open.
        var reading = new TreasureMapWindowReading("ui/map/s1f4/00/s1f400_m.tex", 1088, 1050, 190, 160);
        var r = TreasureMapWindowResolver.Resolve(WesternLaNoscea(), 1, reading);
        Assert.Equal(22, r.Spot?.SpotIndex);
        Assert.Equal(LocationConfidence.Confirmed, r.Confidence);
        Assert.Equal(159f, r.WorldX, 1);
        Assert.Equal(106f, r.WorldZ, 1);
    }

    [Fact]
    public void FarFromEverySpotGivesNoGuess()
    {
        var reading = new TreasureMapWindowReading("ui/map/s1f4/00/s1f400_m.tex", 0, 0, 190, 160);
        var r = TreasureMapWindowResolver.Resolve(WesternLaNoscea(), 1, reading);
        Assert.Null(r.Spot);
        Assert.Equal(LocationConfidence.Unknown, r.Confidence);
    }

    [Fact]
    public void SlightlyOffIsCandidateNotConfirmed()
    {
        // Centre 12 world units from spot 22: plausible, not proof.
        var reading = new TreasureMapWindowReading("ui/map/s1f4/00/s1f400_m.tex", 1088 + 12, 1050, 190, 160);
        var r = TreasureMapWindowResolver.Resolve(WesternLaNoscea(), 1, reading);
        Assert.Equal(22, r.Spot?.SpotIndex);
        Assert.Equal(LocationConfidence.Candidate, r.Confidence);
    }

    [Fact]
    public void UnknownTextureIsNotMatched()
    {
        var r = TreasureMapWindowResolver.Resolve(WesternLaNoscea(), 1, new TreasureMapWindowReading("ui/map/zzzz/00/zzzz00_m.tex", 1088, 1050, 190, 160));
        Assert.Null(r.Spot);
    }

    [Fact]
    public void ScaleAndOffsetAreApplied()
    {
        var map = new MapInfo(1, 1, "x1y1/00", 200, -50, 30);
        // world (160,106) with scale 2 and offset: px = (world + offset) * 2 + 1024
        var px = (160 - 50) * 2 + 1024;
        var py = (106 + 30) * 2 + 1024;
        var (x, z) = TreasureMapWindowResolver.CropCentreToWorld(new TreasureMapWindowReading("", px - 95, py - 80, 190, 160), map);
        Assert.Equal(160f, x, 2);
        Assert.Equal(106f, z, 2);
    }

    [Theory]
    [InlineData("ui/map/s1f4/00/s1f400_m.tex", "s1f4/00")]
    [InlineData("UI/MAP/s1f4/00/s1f400_m.tex", "s1f4/00")]
    [InlineData("ui/uld/TreasureMap.tex", null)]
    [InlineData("ui/map/s1f4/s1f400_m.tex", null)]
    public void TextureIdParsing(string path, string? expected)
    {
        Assert.Equal(expected, TreasureMapWindowResolver.TextureIdFromPath(path));
    }
}

public class TreasureCatalogTests
{
    private static TreasureCatalog Sample()
    {
        var ranks = new[]
        {
            new TreasureRank(28, "Timeworn Br'aaxskin Map", 43557, 2003563, "Br'aaxskin Treasure Map", 8, true),
            new TreasureRank(27, "Timeworn Loboskin Map", 43556, 2003562, "Loboskin Treasure Map", 1, false),
        };
        var spots = new[]
        {
            new TreasureSpot(28, 1, 1191, 50, "Heritage Found", 100, 0, 100, 23.5f, 23.5f),
            new TreasureSpot(28, 0, 1191, 50, "Heritage Found", -200, 0, 50, 17.5f, 22.5f),
            new TreasureSpot(28, 2, 1190, 49, "Shaaloani", 0, 0, 0, 21.5f, 21.5f),
            new TreasureSpot(27, 0, 1191, 50, "Heritage Found", 100, 0, 101, 23.5f, 23.5f),
        };
        return new TreasureCatalog(ranks, spots);
    }

    [Fact]
    public void LooksUpRankByDecipheredKeyItem()
    {
        var c = Sample();
        Assert.Equal(28u, c.RankForKeyItem(2003563)?.RankId);
        Assert.Null(c.RankForKeyItem(1));
    }

    [Fact]
    public void SharedKeyItemResolvesToRankWithSpots()
    {
        // Real data: rank 0 and rank 1 both use key item 2001087 (Leather); only rank 1 has spots.
        var c = new TreasureCatalog(
            [new TreasureRank(0, "Timeworn Leather Map", 1, 2001087, "Leather Treasure Map", 1, false),
             new TreasureRank(1, "Timeworn Leather Map", 1, 2001087, "Leather Treasure Map", 1, false)],
            [new TreasureSpot(1, 21, 138, 18, "Western La Noscea", 639, 0, 333, 34f, 28f)]);
        Assert.Equal(1u, c.RankForKeyItem(2001087)?.RankId);
    }

    [Fact]
    public void SpotsAreOrderedAndFilteredByZone()
    {
        var c = Sample();
        Assert.Equal([0, 1, 2], c.Spots(28).Select(s => s.SpotIndex));
        Assert.Equal(2, c.Spots(28, 1191).Count);
        Assert.Equal(2, c.Zones(28).Count());
    }

    [Fact]
    public void NearestSpotRespectsRankTerritoryAndDistance()
    {
        var c = Sample();
        Assert.Equal(1, c.NearestSpot(28, 1191, 102, 99, 5)?.SpotIndex);
        Assert.Null(c.NearestSpot(28, 1191, 150, 150, 5)); // too far from any spot: no guess
        Assert.Null(c.NearestSpot(28, 9999, 100, 100, 5)); // wrong territory
        Assert.Equal(27u, c.NearestSpot(27, 1191, 100, 100, 5)?.RankId);
    }

    [Fact]
    public void ShortNameDropsTimewornPrefix()
    {
        Assert.Equal("Br'aaxskin Map", Sample().Rank(28)!.ShortName);
    }

    [Fact]
    public void PlayableRanksNewestFirst()
    {
        Assert.Equal([28u, 27u], Sample().PlayableRanks.Select(r => r.RankId));
    }
}
