using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Patrimoine;
using Patrimoine.Services;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

builder.Services.AddScoped(sp => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });
builder.Services.AddScoped<CurrencyService>();
builder.Services.AddScoped<PortfolioAnalyticsService>();
builder.Services.AddScoped<VaultStateService>();
builder.Services.AddScoped<StatementScannerService>();
builder.Services.AddScoped<AppLockService>();
builder.Services.AddScoped<ExcelVaultService>();
builder.Services.AddScoped<SecurityPriceService>();
builder.Services.AddScoped<GenevaTaxService>();
builder.Services.AddScoped<OptimizationAdvisorService>();

await builder.Build().RunAsync();
