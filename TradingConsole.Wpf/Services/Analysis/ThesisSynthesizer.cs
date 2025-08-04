// TradingConsole.Wpf/Services/Analysis/ThesisSynthesizer.cs
// --- MODIFIED: Corrected the GARCH volatility logic to favor option buyers ---
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TradingConsole.Wpf.Services.Analysis;
using TradingConsole.Wpf.ViewModels;

namespace TradingConsole.Wpf.Services
{
    public class ThesisSynthesizer
    {
        private readonly SettingsViewModel _settingsViewModel;
        private readonly SignalLoggerService _signalLoggerService;
        private readonly NotificationService _notificationService;
        private readonly AnalysisStateManager _stateManager;

        public ThesisSynthesizer(SettingsViewModel settingsViewModel, SignalLoggerService signalLoggerService, NotificationService notificationService, AnalysisStateManager stateManager)
        {
            _settingsViewModel = settingsViewModel;
            _signalLoggerService = signalLoggerService;
            _notificationService = notificationService;
            _stateManager = stateManager;
        }

        public void SynthesizeTradeSignal(AnalysisResult result)
        {
            if (result.InstrumentGroup != "INDEX") return;

            MarketThesis thesis = UpdateIntradayThesis(result);
            result.MarketThesis = thesis;

            var (bullDrivers, bearDrivers, conviction, isChoppy) = CalculateConfluenceScore(result, thesis);
            result.BullishDrivers = bullDrivers;
            result.BearishDrivers = bearDrivers;

            if (_stateManager.CurrentMarketPhase == MarketPhase.Opening)
            {
                conviction = (int)Math.Round(conviction * 0.5); // Reduce conviction by 50% during open
            }

            conviction = ApplyTrendFilter(result, conviction);
            result.ConvictionScore = conviction;

            string playbook;
            if (isChoppy)
            {
                playbook = "Choppy / Conflicting Signals";
                thesis = MarketThesis.Choppy;
                result.MarketThesis = thesis;
            }
            else if (conviction >= 7) playbook = "Strong Bullish Conviction";
            else if (conviction >= 3) playbook = "Moderate Bullish Conviction";
            else if (conviction <= -7) playbook = "Strong Bearish Conviction";
            else if (conviction <= -3) playbook = "Moderate Bearish Conviction";
            else playbook = "Neutral / Observe";

            string newPrimarySignal = "Neutral";
            if (!isChoppy)
            {
                if (conviction >= 3) newPrimarySignal = "Bullish";
                else if (conviction <= -3) newPrimarySignal = "Bearish";
            }

            string oldPrimarySignal = result.PrimarySignal;
            result.PrimarySignal = newPrimarySignal;
            result.FinalTradeSignal = playbook;
            result.MarketNarrative = GenerateMarketNarrative(result);

            if (result.PrimarySignal != oldPrimarySignal && oldPrimarySignal != "Initializing")
            {
                if (_stateManager.LastSignalTime.TryGetValue(result.SecurityId, out var lastTime) && (DateTime.UtcNow - lastTime).TotalSeconds < 60)
                {
                    return;
                }
                _stateManager.LastSignalTime[result.SecurityId] = DateTime.UtcNow;

                _signalLoggerService.LogSignal(result);
                Task.Run(() => _notificationService.SendTelegramSignalAsync(result, oldPrimarySignal));
            }
        }

        private int ApplyTrendFilter(AnalysisResult result, int currentConviction)
        {
            bool isAtSupport = result.CustomLevelSignal == "At Key Support" || result.DayRangeSignal == "Near Low" || result.VwapBandSignal == "At Lower Band";
            bool isAtResistance = result.CustomLevelSignal == "At Key Resistance" || result.DayRangeSignal == "Near High" || result.VwapBandSignal == "At Upper Band";

            if (result.MarketStructure == "Trending Up")
            {
                if (currentConviction < 0) return 0;
                if (currentConviction > 0 && isAtSupport) return currentConviction + 2;
            }

            if (result.MarketStructure == "Trending Down")
            {
                if (currentConviction > 0) return 0;
                if (currentConviction < 0 && isAtResistance) return currentConviction - 2;
            }

            return currentConviction;
        }

        private (List<string> BullishDrivers, List<string> BearishDrivers, int Score, bool IsChoppy) CalculateConfluenceScore(AnalysisResult r, MarketThesis thesis)
        {
            var bullDrivers = new List<string>();
            var bearDrivers = new List<string>();

            int structureScore = 0;
            int momentumScore = 0;
            int confirmationScore = 0;
            int volatilityScore = 0;

            // Hurst Exponent integration
            int hurstScore = 0;
            if (r.HurstSignal == "Trending")
            {
                hurstScore = (r.LTP > r.Vwap) ? 3 : -3;
            }

            // --- REVISED: GARCH Volatility Forecast integration for an OPTION BUYER ---
            if (r.VolatilityForecastSignal == "Expanding")
            {
                // Expanding volatility is FAVORABLE for option buyers as it increases vega.
                volatilityScore = 2;
            }
            else if (r.VolatilityForecastSignal == "Contracting")
            {
                // Contracting volatility (vol crush) is UNFAVORABLE for option buyers.
                volatilityScore = -1;
            }
            // --- END of GARCH integration ---

            if (r.MarketStructure == "Trending Up") structureScore += 3;
            if (r.MarketStructure == "Trending Down") structureScore -= 3;
            if (r.YesterdayProfileSignal == "Trading Above Y-VAH") structureScore += 2;
            if (r.YesterdayProfileSignal == "Trading Below Y-VAL") structureScore -= 2;

            if (r.PriceVsVwapSignal == "Above VWAP") momentumScore += 2;
            if (r.PriceVsVwapSignal == "Below VWAP") momentumScore -= 2;
            if (r.EmaSignal5Min == "Bullish Cross") momentumScore += 2;
            if (r.EmaSignal5Min == "Bearish Cross") momentumScore -= 2;
            if (r.CandleSignal5Min.Contains("Bullish")) momentumScore += 1;
            if (r.CandleSignal5Min.Contains("Bearish")) momentumScore -= 1;

            if (r.VolumeSignal == "Volume Burst" && r.LTP > r.Vwap) confirmationScore += 2;
            if (r.VolumeSignal == "Volume Burst" && r.LTP < r.Vwap) confirmationScore -= 2;
            if (r.OiSignal == "Long Buildup") confirmationScore += 2;
            if (r.OiSignal == "Short Buildup") confirmationScore -= 2;
            if (r.IntradayIvSpikeSignal == "IV Spike Up") confirmationScore += 1;

            bool isChoppy = (Math.Abs(structureScore) < 2 && Math.Abs(momentumScore) < 2) ||
                            (structureScore > 2 && momentumScore < -2) ||
                            (structureScore < -2 && momentumScore > 2);

            int finalScore = structureScore + momentumScore + confirmationScore + hurstScore + volatilityScore;

            if (hurstScore > 0) bullDrivers.Add($"Market is Trending (Hurst) (+{hurstScore})"); else if (hurstScore < 0) bearDrivers.Add($"Market is Trending (Hurst) ({hurstScore})");
            if (volatilityScore > 0) bullDrivers.Add($"Volatility Expanding (+{volatilityScore})"); else if (volatilityScore < 0) bearDrivers.Add($"Volatility Contracting ({volatilityScore})");
            if (structureScore > 0) bullDrivers.Add($"Structure Bullish (+{structureScore})"); else if (structureScore < 0) bearDrivers.Add($"Structure Bearish ({structureScore})");
            if (momentumScore > 0) bullDrivers.Add($"Momentum Bullish (+{momentumScore})"); else if (momentumScore < 0) bearDrivers.Add($"Momentum Bearish ({momentumScore})");
            if (confirmationScore > 0) bullDrivers.Add($"Confirmation Bullish (+{confirmationScore})"); else if (confirmationScore < 0) bearDrivers.Add($"Confirmation Bearish ({confirmationScore})");

            return (bullDrivers, bearDrivers, finalScore, isChoppy);
        }

        private MarketThesis UpdateIntradayThesis(AnalysisResult result) { DominantPlayer player = DetermineDominantPlayer(result); result.DominantPlayer = player; if (result.MarketStructure == "Trending Up") { if (player == DominantPlayer.Buyers) return MarketThesis.Bullish_Trend; if (player == DominantPlayer.Sellers) return MarketThesis.Bullish_Rotation; return MarketThesis.Bullish_Trend; } if (result.MarketStructure == "Trending Down") { if (player == DominantPlayer.Sellers) return MarketThesis.Bearish_Trend; if (player == DominantPlayer.Buyers) return MarketThesis.Bearish_Rotation; return MarketThesis.Bearish_Trend; } return MarketThesis.Balancing; }
        private DominantPlayer DetermineDominantPlayer(AnalysisResult result) { int buyerEvidence = 0; int sellerEvidence = 0; if (result.PriceVsVwapSignal == "Above VWAP") buyerEvidence++; if (result.PriceVsVwapSignal == "Below VWAP") sellerEvidence++; if (result.EmaSignal5Min == "Bullish Cross") buyerEvidence++; if (result.EmaSignal5Min == "Bearish Cross") sellerEvidence++; if (result.OiSignal == "Long Buildup") buyerEvidence++; if (result.OiSignal == "Short Buildup") sellerEvidence++; if (buyerEvidence > sellerEvidence) return DominantPlayer.Buyers; if (sellerEvidence > buyerEvidence) return DominantPlayer.Sellers; return DominantPlayer.Balance; }
        private string GenerateMarketNarrative(AnalysisResult r) { return $"Thesis: {r.MarketThesis}. Dominant Player: {r.DominantPlayer}. Open: {r.OpenTypeSignal}. vs VWAP: {r.PriceVsVwapSignal}."; }
    }
}
