using Core.DTOs;
using Desktop.Client.Services;
using System;
using System.Net.Http;
using Xunit;

namespace CommandCenter.Tests;

public class ExchangeRateServiceRateNormalizationTests
{
    private static ExchangeRateService CreateService()
    {
        using var httpClient = new HttpClient { BaseAddress = new Uri("http://localhost:5000/") };
        return new ExchangeRateService(httpClient);
    }

    [Fact]
    public void CurrentRate_WhenRateExact_RoundsUpToCeiling2Decimals()
    {
        var service = CreateService();
        try
        {
            service.CurrentRate = 36.502175m;
            Assert.Equal(36.51m, service.CurrentRate);
        }
        finally
        {
            service.Dispose();
        }
    }

    [Fact]
    public void SetCurrentRateSynchronously_WhenRateExact_RoundsUpToCeiling2Decimals()
    {
        var service = CreateService();
        try
        {
            service.SetCurrentRateSynchronously(36.502175m);
            Assert.Equal(36.51m, service.CurrentRate);
        }
        finally
        {
            service.Dispose();
        }
    }

    // S5 (#10 Desktop): ceiling only for Dual USD/VES (or no profile loaded, which defaults to it);
    // a non-VES Dual profile must keep the quoted precision (0.9185 must not become 0.92).
    private static void ResetProfile() => CurrencyDisplay.SetMonetaryProfile(null);

    private static void SetDualProfile(string secondaryCode, string secondarySymbol) =>
        CurrencyDisplay.SetMonetaryProfile(new MonetaryProfileDto
        {
            Mode = MonetaryMode.Dual,
            PrimaryCurrencyCode = "USD",
            PrimaryCurrencySymbol = "$",
            SecondaryCurrencyCode = secondaryCode,
            SecondaryCurrencySymbol = secondarySymbol
        });

    [Fact]
    public void CurrentRate_WhenDualUsdVesProfile_CeilingsTo2Decimals()
    {
        SetDualProfile("VES", "Bs.S");
        try
        {
            var service = CreateService();
            try
            {
                service.CurrentRate = 36.502175m;
                Assert.Equal(36.51m, service.CurrentRate);
            }
            finally
            {
                service.Dispose();
            }
        }
        finally
        {
            ResetProfile();
        }
    }

    [Fact]
    public void CurrentRate_WhenNoProfileLoaded_CeilingsTo2Decimals()
    {
        ResetProfile();
        var service = CreateService();
        try
        {
            service.CurrentRate = 36.502175m;
            Assert.Equal(36.51m, service.CurrentRate);
        }
        finally
        {
            service.Dispose();
        }
    }

    [Fact]
    public void SetCurrentRateSynchronously_WhenDualUsdEurProfile_PreservesRatePrecision()
    {
        SetDualProfile("EUR", "€");
        try
        {
            var service = CreateService();
            try
            {
                service.SetCurrentRateSynchronously(0.9185m);
                Assert.Equal(0.9185m, service.CurrentRate);
            }
            finally
            {
                service.Dispose();
            }
        }
        finally
        {
            ResetProfile();
        }
    }

    [Fact]
    public void SetCurrentRateSynchronously_WhenRateAlreadyRounded_IsIdempotent()
    {
        var service = CreateService();
        try
        {
            service.SetCurrentRateSynchronously(36.51m);
            Assert.Equal(36.51m, service.CurrentRate);
            service.SetCurrentRateSynchronously(36.51m);
            Assert.Equal(36.51m, service.CurrentRate);
        }
        finally
        {
            service.Dispose();
        }
    }
}