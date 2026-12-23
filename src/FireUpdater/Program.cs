using FireUpdater.Workers;

if (args is [WorkerProcess.Argument]) WorkerProcess.Serve();
return 0;
