using Media.Application;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Media.Application.Migrations
{
    [DbContext(typeof(MediaDb))]
    [Migration("20261220120000_AccountJobAttempts")]
    partial class AccountJobAttempts
    {
    }
}
