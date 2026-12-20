using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Catalog.Contracts.Interfaces;

namespace TrustRent.Modules.Catalog.Repositories;

public class CatalogUnitOfWork : ICatalogUnitOfWork
{
    private readonly CatalogDbContext _context;
    private IPropertyRepository? _propertyRepository;

    private readonly IdentityDbContext? _identity;

    public CatalogUnitOfWork(CatalogDbContext context, IdentityDbContext? identity = null)
    {
        _context = context;
        _identity = identity;
    }

    public IPropertyRepository Properties => _propertyRepository ??= new PropertyRepository(_context, _identity);

    public async Task<int> SaveChangesAsync() => await _context.SaveChangesAsync();

    public void Dispose() => _context.Dispose();
}