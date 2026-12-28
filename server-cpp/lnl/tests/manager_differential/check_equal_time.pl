use strict;
use warnings;
sub rows {
    open my $f,'<',shift or die $!;
    return map {chomp; [split ' ']} <$f>;
}
my @cs=rows($ARGV[0]);
my @cpp=rows($ARGV[1]);
die 'two roles required' unless @cs==2 && @cpp==2;
for my $role (0,1) {
    my $ref=$cs[$role];my $port=$cpp[$role];
    die 'incomplete trace' unless @$ref==7 && @$port==7;
    for my $i (0..6) {
        next if $i==4;
        die "external difference in role $role step $i" unless $ref->[$i] eq $port->[$i];
    }
    my $connected='4:1024:-:-:0.0:';
    my $accept='s25001.070080B5F7F57F9F08000000000000';
    die 'duplicate reply' unless $ref->[3] eq $connected.($role==0?'':$accept);
    die 'C# internal outcome' unless $ref->[4] eq $connected.'handled'.($role==0?1:0);
    die 'C++ internal outcome' unless $port->[4] eq $connected.'handled0';
    die 'subsequent receive' unless $port->[6] eq $connected.'r0.4.17';
}
print "PASS both connection directions: duplicate-request response, state and subsequent receive\n";
