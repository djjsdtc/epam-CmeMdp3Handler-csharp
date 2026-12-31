namespace Epam.CmeMdp3Handler.MktData.Enums
{
    public enum MDEntryType
    {
        Bid,
        Offer,
        Trade,
        OpeningPrice,
        SettlementPrice,
        TradingSessionHighPrice,
        TradingSessionLowPrice,
        TradeVolume,
        OpenInterest,
        ImpliedBid,
        ImpliedOffer,
        EmptyBook,
        SessionHighBid,
        SessionLowOffer,
        FixingPrice,
        ElectronicVolume,
        ThresholdLimitsandPriceBandVariation,
        Vwap,
        MarketBestOffer,
        MarketBestBid,
        Unknown
    }

    public static class MDEntryTypeExtensions
    {
        public static MDEntryType FromFIX(char fixValue) => fixValue switch
        {
            '0' => MDEntryType.Bid,
            '1' => MDEntryType.Offer,
            '2' => MDEntryType.Trade,
            '4' => MDEntryType.OpeningPrice,
            '6' => MDEntryType.SettlementPrice,
            '7' => MDEntryType.TradingSessionHighPrice,
            '8' => MDEntryType.TradingSessionLowPrice,
            '9' => MDEntryType.Vwap,
            'w' => MDEntryType.MarketBestOffer,
            'x' => MDEntryType.MarketBestBid,
            'B' => MDEntryType.TradeVolume,
            'C' => MDEntryType.OpenInterest,
            'E' => MDEntryType.ImpliedBid,
            'F' => MDEntryType.ImpliedOffer,
            'J' => MDEntryType.EmptyBook,
            'N' => MDEntryType.SessionHighBid,
            'O' => MDEntryType.SessionLowOffer,
            'W' => MDEntryType.FixingPrice,
            'e' => MDEntryType.ElectronicVolume,
            'g' => MDEntryType.ThresholdLimitsandPriceBandVariation,
            _   => MDEntryType.Unknown
        };
    }
}
