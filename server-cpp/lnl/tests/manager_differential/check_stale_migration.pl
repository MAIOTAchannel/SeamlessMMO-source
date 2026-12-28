use strict;
use warnings;
# The two endpoints are fixed test addresses. Check every transition after the
# source endpoint was reassigned; pre-poll observations must still match.
my ($ref_file,$port_file)=@ARGV;
sub read_trace {
    open my $input,'<',$_[0] or die $!;
    my @states=split ' ',<$input>;
    die "expected 15 observations" unless @states==15;
    return @states;
}
my @ref=read_trace($ref_file);
my @port=read_trace($port_file);
for my $i (0..5) { die "pre-poll difference at step $i" if $ref[$i] ne $port[$i]; }
my $out='2:1024:-:-:0.0:';
my $con='4:1024:-:-:0.0:';
die 'replacement missing before poll' unless $ref[5] eq $out.'current,none';
my @expected_ref=map { $out.$_ } ('m25001','none,prior','','','s25001.0F','','','','');
my @expected_port=($out,$out.'current,none',$con,$con.'c',$con,$con.'r0.4.17',$con,
                   '4:1024:0.0.0.0.0.0:-:0.0:','4:1024:1.0.0.0.1.0:-:0.0:s25001.2200000201000B');
for my $i (6..14) {
    die "C# step $i got $ref[$i]" if $ref[$i] ne $expected_ref[$i-6];
    die "C++ step $i got $port[$i]" if $port[$i] ne $expected_port[$i-6];
}
print "PASS stale migration after outbound replacement: route owners, callback, connect, receive and send\n";
