// Drop-in replacement for `package:http` (import it `as http`) that sends the
// session token on every request and ends the session when the API rejects it.
import 'dart:convert';

import 'package:http/http.dart' as http;
import 'package:shared_preferences/shared_preferences.dart';

export 'package:http/http.dart' show Response, StreamedResponse, MultipartFile, ClientException;

/// Called once when a request that carried a token comes back 401.
void Function()? onSessionExpired;

Future<String?> _token() async {
  final prefs = await SharedPreferences.getInstance();
  return prefs.getString('jwt_token');
}

Map<String, String> _withAuth(Map<String, String>? headers, String? token) {
  final merged = <String, String>{...?headers};
  if (token != null) merged['Authorization'] = 'Bearer $token';
  return merged;
}

Future<void> _checkSession(int statusCode, String? token) async {
  if (statusCode != 401 || token == null) return;
  final prefs = await SharedPreferences.getInstance();
  // Parallel requests share a token; only the first rejection ends the session.
  if (prefs.getString('jwt_token') != token) return;
  await prefs.clear();
  onSessionExpired?.call();
}

Future<http.Response> get(Uri url, {Map<String, String>? headers}) async {
  final token = await _token();
  final response = await http.get(url, headers: _withAuth(headers, token));
  await _checkSession(response.statusCode, token);
  return response;
}

Future<http.Response> post(Uri url, {Map<String, String>? headers, Object? body, Encoding? encoding}) async {
  final token = await _token();
  final response = await http.post(url, headers: _withAuth(headers, token), body: body, encoding: encoding);
  await _checkSession(response.statusCode, token);
  return response;
}

Future<http.Response> put(Uri url, {Map<String, String>? headers, Object? body, Encoding? encoding}) async {
  final token = await _token();
  final response = await http.put(url, headers: _withAuth(headers, token), body: body, encoding: encoding);
  await _checkSession(response.statusCode, token);
  return response;
}

Future<http.Response> delete(Uri url, {Map<String, String>? headers, Object? body, Encoding? encoding}) async {
  final token = await _token();
  final response = await http.delete(url, headers: _withAuth(headers, token), body: body, encoding: encoding);
  await _checkSession(response.statusCode, token);
  return response;
}

class MultipartRequest extends http.MultipartRequest {
  MultipartRequest(super.method, super.url);

  @override
  Future<http.StreamedResponse> send() async {
    final token = await _token();
    if (token != null) headers['Authorization'] = 'Bearer $token';
    final response = await super.send();
    await _checkSession(response.statusCode, token);
    return response;
  }
}
