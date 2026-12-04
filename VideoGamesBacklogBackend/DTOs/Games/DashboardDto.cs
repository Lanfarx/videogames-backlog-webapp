namespace VideoGamesBacklogBackend.DTOs.Games;

// Month = "yyyy-MM"
public record MonthValueDto(string Month, int Value);

public record DayGameDto(string Title, int Hours);

// Date = "yyyy-MM-dd"
public record DayValueDto(string Date, int Value, List<DayGameDto> TopGames, int OtherGamesCount);

public class DashboardDto
{
    public List<MonthValueDto> HoursPerMonth { get; set; } = [];
    public List<MonthValueDto> BacklogTrend { get; set; } = [];
    public List<DayValueDto> HoursPerDay { get; set; } = [];
}
