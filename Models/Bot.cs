using System;
using System.Collections.Generic;

namespace Bot_web_api.Models;

public partial class Bot
{
    public int Id { get; set; }

    public string? Bot1 { get; set; }

    public string? Symbol { get; set; }

    public string? Signal { get; set; }

    public DateTime? SignalCandleTime { get; set; }

    public decimal? Price { get; set; }

    public string? NomeTitolo { get; set; }
}
