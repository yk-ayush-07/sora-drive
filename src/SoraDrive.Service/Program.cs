using SoraDrive.Service;
using SoraDrive.SyncEngine;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "SoraDriveService";
});
builder.Services.AddSingleton<SoraSyncOrchestrator>();
builder.Services.AddHostedService<Worker>();

var host = builder.Build();
host.Run();
