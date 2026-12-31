namespace Epam.CmeMdp3Handler.MktData
{
    public interface IImpliedBook
    {
        const int PlatformImpliedBookDepth = 2;

        int GetSecurityId();
        /// <summary>Original packet sending time in milliseconds, or zero if unavailable.</summary>
        long GetLastReceivedTime() => 0;
        IImpliedBookPriceLevel GetBid(byte level);
        IImpliedBookPriceLevel GetOffer(byte level);
    }
}
