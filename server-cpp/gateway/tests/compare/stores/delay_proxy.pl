# Test fixture. Delay the outbound Lua commands, including individually pipelined commands.
use strict;
use warnings;
use IO::Socket::INET;
use Time::HiRes qw(usleep);
my ($port, $target, $delay_file) = @ARGV;
my $listener = IO::Socket::INET->new(LocalAddr => '127.0.0.1', LocalPort => $port,
    Listen => 8, ReuseAddr => 1) or die "listen: $!";
$SIG{CHLD} = 'IGNORE';
while (my $client = $listener->accept) {
    my $pid = fork(); defined $pid or die "fork: $!";
    next if $pid;
    close $listener;
    my $redis = IO::Socket::INET->new(PeerAddr => $target) or die "connect: $!";
    $pid = fork(); defined $pid or die "fork: $!";
    if (!$pid) {
        while (sysread($redis, my $bytes, 32768)) {
            if (-e "$delay_file.fragments" && $bytes =~ /^\$256\r\n/) {
                while (length($bytes) > 64) {
                    print {$client} substr($bytes, 0, 64, "") or exit;
                    usleep(350_000);
                }
            }
            print {$client} $bytes or last;
        }
        exit;
    }
    while (defined(my $header = <$client>)) {
        my $frame = $header;
        $header =~ /^\*(\d+)\r\n$/ or die "expected RESP command";
        my $count = $1;
        my $command;
        for (1..$count) {
            my $length = <$client>;
            defined $length && $length =~ /^\$(\d+)\r\n$/ or die "expected bulk string";
            my $size = $1 + 2;
            my $value = '';
            while (length($value) < $size) {
                read($client, $value, $size-length($value), length($value)) or exit;
            }
            $frame .= $length . $value;
            $command //= substr($value, 0, -2);
        }
        usleep(700_000) if -e $delay_file && $command =~ /^(SCRIPT|EVALSHA|EVAL)$/i;
        print {$redis} $frame or last;
    }
    shutdown($redis, 1);
    exit;
}
