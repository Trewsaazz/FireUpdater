using FireUpdater.Workers;

if (args is [WorkerProcess.Argument]) return WorkerProcess.Serve();
return 0;
