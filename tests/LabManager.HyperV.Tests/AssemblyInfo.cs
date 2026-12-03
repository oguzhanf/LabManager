// Every test in this assembly reads the same Hyper-V host over WMI. Running them
// in parallel makes them contend on that one resource, which both slows them down
// and makes the timing assertions meaningless.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
