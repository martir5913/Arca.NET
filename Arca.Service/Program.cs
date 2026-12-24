using Arca.Core.Common;
using Arca.Service;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddWindowsService(options =>
{
    options.ServiceName = ArcaConstants.WindowsServiceName;
});

builder.Services.AddHostedService<VaultHostWorker>();

var host = builder.Build();
host.Run();
