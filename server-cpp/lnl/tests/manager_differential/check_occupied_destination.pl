use strict;
use warnings;
my ($implementation,$file)=@ARGV;
open my $f,'<',$file or die $!;
my @seen=split ' ',<$f>;
die "incomplete observations" unless @seen==9;
my $mover='32:1024:-:-:0.0:';
die 'owners before poll' unless $seen[5] eq $mover.'current,prior';
my @expected=$implementation eq 'cs'
    ? ('4:1024:-:-:0.0:m25001','4:1024:-:-:0.0:none,prior','4:1024:-:-:0.0:')
    : ('16:1024:-:-:0.0:','16:1024:-:-:0.0:current,prior','16:1024:-:-:0.0:dPeerNotFound');
for my $i(0..2) {die "$implementation observation $i: $seen[6+$i]" unless $seen[6+$i] eq $expected[$i];}
print "PASS $implementation occupied destination: state, route owners and notifications\n";
