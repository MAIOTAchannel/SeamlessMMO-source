use strict;
use warnings;
my @prefix=qw(ipp oxp ippafgjpp ippsbuu oxpmput ippzfgp olpp oipnp ippefgt ippdkpo);
my @actions=split //,'ipnolxdkmazbfgsvetujpp';
my $state=31511;
for my $seed (0..511){
    my $trace=$prefix[$seed%@prefix];
    while(length($trace)<64){
        $state=(1664525*$state+1013904223)&0xffffffff;
        $trace.=$actions[($state>>16)%@actions];
    }
    print "$trace\n";
}
# Generate interleaved manager frames and application operations. Once there are
# pending reliable packets, W advances both real C# resend time and the C++ fake clock.
for my $seed (0..23) {
    my $trace='o';
    for (1..5) {
        $state=(1664525*$state+1013904223)&0xffffffff;
        $trace.=('T','U','p')[($state>>16)%3];
    }
    $trace.='xp';
    for (1..6) {
        $state=(1664525*$state+1013904223)&0xffffffff;
        $trace.=('W','U','p','b')[($state>>16)%4];
    }
    print "$trace\n";
}
