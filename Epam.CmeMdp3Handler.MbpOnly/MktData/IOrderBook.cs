namespace Epam.CmeMdp3Handler.MktData
{
    public interface IOrderBook
    {
        int GetSecurityId();
        /// <summary>Original packet sending time in milliseconds, or zero if unavailable.</summary>
        long GetLastReceivedTime() => 0;
        byte GetDepth();
        IOrderBookPriceLevel GetBid(byte level);
        IOrderBookPriceLevel GetOffer(byte level);
    }
}
