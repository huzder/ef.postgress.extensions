namespace ef.postgress.extensions.Tests.TableExpressionsTests;

public class CompositionTests
{
    private IQueryable<(int id, bool state)> Query1;
    private IQueryable<(int id, string name)> Query2;
    
    public void First_Call_Opens_Root()
    {

        var cte1 = Query1.ToCte(rootCte =>
            Query2.ToCte(subCte =>
                rootCte.Select()));
    }
}