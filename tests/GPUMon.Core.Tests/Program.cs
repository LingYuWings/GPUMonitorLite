using GPUMon.Core.Tests;

var suites = new (string Suite, IEnumerable<(string Name, Func<Task> Run)> Tests)[]
{
    ("AggregationAndNullTests", AggregationAndNullTests.GetTests()),
    ("MultiGpuIsolationTests", MultiGpuIsolationTests.GetTests()),
    ("ProcessLifecycleTests", ProcessLifecycleTests.GetTests()),
    ("WindowAndServiceTests", WindowAndServiceTests.GetTests()),
    ("PresentationHelperTests", PresentationHelperTests.GetTests()),
};

int passed = 0, failed = 0;
foreach (var (suite, tests) in suites)
{
    Console.WriteLine($"== {suite} ==");
    foreach (var (name, run) in tests)
    {
        try
        {
            await run();
            passed++;
            Console.WriteLine($"  PASS  {name}");
        }
        catch (Exception ex)
        {
            failed++;
            Console.Error.WriteLine($"  FAIL  {name}");
            Console.Error.WriteLine($"        {ex.Message}");
        }
    }
}

Console.WriteLine($"Summary: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
