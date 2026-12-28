#include <seamless/auth/auth.hpp>
#include <seamless/common/config.hpp>
#include <seamless/common/shutdown.hpp>
#include <openssl/pem.h>
#include <openssl/pkcs12.h>
#include <sys/mman.h>
#include <unistd.h>
#include <algorithm>
#include <iostream>

extern char** environ;

namespace seamless::auth {
namespace {
class MemoryPem {
public:
    MemoryPem() = default;
    ~MemoryPem() { if (fd_ >= 0) close(fd_); }
    MemoryPem(const MemoryPem&) = delete;
    MemoryPem& operator=(const MemoryPem&) = delete;

    bool create() {
        fd_ = memfd_create("seamless-auth-tls", MFD_CLOEXEC);
        return fd_ >= 0;
    }

    std::string path() const { return "/proc/self/fd/" + std::to_string(fd_); }
    int fd() const { return fd_; }
private:
    int fd_ = -1;
};

void read_pkcs12(const Options& options, MemoryPem& certificate, MemoryPem& key) {
    const auto fail = [] { throw common::ConfigurationError("TLS certificate rejected."); };
    std::unique_ptr<BIO, decltype(&BIO_free)> input(BIO_new_file(options.certificate.c_str(), "rb"), BIO_free);
    if (!input) fail();
    std::unique_ptr<PKCS12, decltype(&PKCS12_free)> bundle(d2i_PKCS12_bio(input.get(), nullptr), PKCS12_free);
    if (!bundle) fail();
    EVP_PKEY* raw_key = nullptr;
    X509* raw_certificate = nullptr;
    const int parsed = PKCS12_parse(bundle.get(), options.certificate_password.c_str(),
        &raw_key, &raw_certificate, nullptr);
    std::unique_ptr<EVP_PKEY, decltype(&EVP_PKEY_free)> private_key(raw_key, EVP_PKEY_free);
    std::unique_ptr<X509, decltype(&X509_free)> public_certificate(raw_certificate, X509_free);
    if (!parsed || !private_key || !public_certificate || !certificate.create() || !key.create()) fail();
    std::unique_ptr<BIO, decltype(&BIO_free)> cert_pem(BIO_new_fd(certificate.fd(), BIO_NOCLOSE), BIO_free);
    std::unique_ptr<BIO, decltype(&BIO_free)> key_pem(BIO_new_fd(key.fd(), BIO_NOCLOSE), BIO_free);
    if (!cert_pem || !key_pem || PEM_write_bio_X509(cert_pem.get(), public_certificate.get()) != 1 ||
        PEM_write_bio_PrivateKey(key_pem.get(), private_key.get(), nullptr, nullptr, 0, nullptr, nullptr) != 1)
        fail();
}

bool kestrel_endpoints_configured() {
    for (auto entry = environ; *entry; ++entry) {
        auto name = std::string_view(*entry);
        name = name.substr(0, name.find('='));
        const auto key = username_key(name);
        for (const std::string_view prefix : {"user:kestrel__endpoints", "user:kestrel:endpoints"}) {
            if (key == prefix || key.starts_with(std::string(prefix) + "__") ||
                key.starts_with(std::string(prefix) + ":")) return true;
        }
    }
    return false;
}

int serve(const Options& options, std::unique_ptr<common::HttpServer> server);

int run_server(const Options& options) {
    if (options.loopback && kestrel_endpoints_configured()) {
        std::cerr << "[FATAL] AuthServer loopback binding cannot be combined with configured Kestrel endpoints.\n";
        return common::configuration_exit_code;
    }

    auto listener = make_http_options(options);
    listener.certificate_pem = options.certificate;
    listener.private_key_pem = options.certificate.empty() ? std::string{} : options.key;
    std::unique_ptr<common::HttpServer> server;
    try {
        MemoryPem bundle_cert, bundle_key;
        if (!options.certificate.empty() && options.key.empty()) {
            read_pkcs12(options, bundle_cert, bundle_key);
            listener.certificate_pem = bundle_cert.path();
            listener.private_key_pem = bundle_key.path();
        }
        server = std::make_unique<common::HttpServer>(listener);
    } catch (const std::exception&) {
        if (!options.certificate.empty()) throw common::ConfigurationError("TLS certificate rejected.");
        throw;
    }
    return serve(options, std::move(server));
}

int serve(const Options& options, std::unique_ptr<common::HttpServer> server) {
    AuthMetrics metrics;
    const UserStore users(options.database, false, &metrics);
    if (users.initialize() != StoreError::none) {
        std::cerr << "[FATAL] AuthServer could not initialize SQLite.\n";
        return 1;
    }
    common::ShutdownSignal shutdown;
    register_service(*server, options, users, metrics);
    std::cout << "AuthServer starting: " << options.describe() << std::endl;
    const auto port = server->start();
    const auto protocol = options.certificate.empty() ? "http" : "https";
    std::cout << "Now listening on: " << protocol << "://"
              << (options.loopback ? "127.0.0.1" : "[::]") << ':' << port << std::endl;
    shutdown.wait();
    server->stop();
    server->wait_for_handlers();
    return 0;
}
}
}

int main(int argc, char** argv) {
    using namespace seamless;
    if (argc == 2 && std::string_view(argv[1]) == "--control-panel-users")
        return auth::run_cli(std::cin, std::cout, common::env_raw);
    try {
        return auth::run_server(auth::Options::read(common::env_raw));
    } catch (const common::ConfigurationError& error) {
        std::cerr << "[FATAL] AuthServer configuration rejected: " << error.what() << '\n';
        return common::configuration_exit_code;
    } catch (const std::exception&) {
        std::cerr << "[FATAL] AuthServer startup failed.\n";
        return 1;
    }
}
