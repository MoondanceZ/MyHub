#pragma once
#include <mbedtls/ecdh.h>
#include <mbedtls/hkdf.h>
#include <mbedtls/platform_util.h>
#include <mbedtls/sha256.h>
#include <esp_random.h>

namespace paired {
// Numeric comparison. Commit to a fresh P-256 public point before seeing
// the desktop point. Open the commitment only once, after binding both points.
// The displayed digits never serve as the encryption key.
class Exchange {
  uint8_t secret[32]{},opening[65]{}; // stage || device X || device Y
  bool pending=false;
  static int randomBytes(void*,uint8_t* out,size_t n){esp_fill_random(out,n);return 0;}
public:
  void reset(){
    mbedtls_platform_zeroize(secret,sizeof(secret));
    memset(opening,0,sizeof(opening));
    pending=false;
  }
  bool begin(uint8_t* commitment){
    reset();
    mbedtls_ecp_group group;
    mbedtls_ecp_point point;
    mbedtls_mpi d;
    mbedtls_ecp_group_init(&group);
    mbedtls_ecp_point_init(&point);
    mbedtls_mpi_init(&d);
    size_t n=0;
    bool ok=!mbedtls_ecp_group_load(&group,MBEDTLS_ECP_DP_SECP256R1) &&
      !mbedtls_ecp_gen_keypair(&group,&d,&point,randomBytes,nullptr) &&
      !mbedtls_mpi_write_binary(&d,secret,32) &&
      !mbedtls_ecp_point_write_binary(&group,&point,MBEDTLS_ECP_PF_UNCOMPRESSED,&n,opening,65) && n==65;
    mbedtls_mpi_free(&d);
    mbedtls_ecp_point_free(&point);
    mbedtls_ecp_group_free(&group);
    opening[0]=8; // Independent assistant only.
    pending=ok && !mbedtls_sha256(opening,65,commitment,0);
    if(!pending) reset();
    return pending;
  }
  bool finish(const uint8_t* desktop,uint8_t* reveal,uint8_t* key,char* digits){
    if(!pending) return false;
    pending=false;
    uint8_t point[65]={4},transcript[129],salt[32],shared[32]{},material[24]{};
    memcpy(point+1,desktop,64);
    memcpy(transcript,opening,65);
    memcpy(transcript+65,desktop,64);
    constexpr char info[]="DeskHub.Pair.v2";
    mbedtls_ecp_group group;
    mbedtls_ecp_point peer;
    mbedtls_mpi d,z;
    mbedtls_ecp_group_init(&group);
    mbedtls_ecp_point_init(&peer);
    mbedtls_mpi_init(&d);
    mbedtls_mpi_init(&z);
    bool ok=!mbedtls_ecp_group_load(&group,MBEDTLS_ECP_DP_SECP256R1) &&
      !mbedtls_ecp_point_read_binary(&group,&peer,point,65) && !mbedtls_ecp_check_pubkey(&group,&peer) &&
      !mbedtls_mpi_read_binary(&d,secret,32) &&
      !mbedtls_ecdh_compute_shared(&group,&z,&peer,&d,randomBytes,nullptr) &&
      !mbedtls_mpi_write_binary(&z,shared,32) && !mbedtls_sha256(transcript,sizeof(transcript),salt,0) &&
      !mbedtls_hkdf(mbedtls_md_info_from_type(MBEDTLS_MD_SHA256),salt,32,shared,32,
        reinterpret_cast<const uint8_t*>(info),sizeof(info)-1,material,sizeof(material));
    if(ok){
      memcpy(reveal,opening,65);
      memcpy(key,material,16);
      uint64_t number=0;
      for(int i=16;i<24;i++) number=(number<<8)|material[i];
      snprintf(digits,9,"%08u",unsigned(number%100000000));
    }
    mbedtls_mpi_free(&d);
    mbedtls_mpi_free(&z);
    mbedtls_ecp_point_free(&peer);
    mbedtls_ecp_group_free(&group);
    mbedtls_platform_zeroize(shared,sizeof(shared));
    mbedtls_platform_zeroize(material,sizeof(material));
    reset();
    return ok;
  }
};
}
