using System;

namespace SqlXmlAnalyzer.Core.Models
{
    public class StatisticsInfo
    {
        public string Database { get; set; } = string.Empty;
        public string Schema { get; set; } = string.Empty;
        public string Table { get; set; } = string.Empty;
        public string Statistics { get; set; } = string.Empty;
        public DateTime? LastUpdate { get; set; }
        public long ModificationCount { get; set; }
        public double SamplingPercent { get; set; }

        public int AgeInDays => LastUpdate.HasValue ? (DateTime.Now - LastUpdate.Value).Days : 0; // default 0 if not updated yet or unknown

        public bool IsStale => AgeInDays > 30;

        public bool IsLowSampling => SamplingPercent > 0 && SamplingPercent < 20;

        public string StatusText
        {
            get
            {
                if (IsStale) return "更新账龄线索（未证实失准）";
                if (ModificationCount > 1000) return "修改量线索（需核对分布）";
                if (IsLowSampling) return "采样率线索（需核对估算）";
                return "未见账龄/修改/采样线索";
            }
        }

        // These are metadata observations, not measurements of query regression.
        // IsStale remains a compatibility age indicator; it does not prove bad estimates.
        public string Severity => "Info";
    }
}
