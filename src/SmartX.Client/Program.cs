using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using SmartX.Client;
using SmartX.Client.Services;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

// Kept in config so the same build works against a local run or a container.
var apiBaseUrl = builder.Configuration["ApiBaseUrl"] ?? "http://localhost:5180";

builder.Services.AddScoped(_ => new HttpClient { BaseAddress = new Uri(apiBaseUrl) });
builder.Services.AddScoped<SmartXApiClient>();
builder.Services.AddScoped<OperatorSession>();
builder.Services.AddScoped<CommandStreamState>();
builder.Services.AddScoped<IngestionState>();
builder.Services.AddScoped<TopologyState>();

await builder.Build().RunAsync();
